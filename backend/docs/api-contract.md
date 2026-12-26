# API contract, version 1

Base path `/api/v1`, JSON only, same origin only. [openapi.json](openapi.json) has every field and is compared with the server by a test. The web page uses this API through `api.ts`.

## Session

1. `GET /session` returns `{ "user": null, "sessionId": null, "csrfToken": "…", "microsoft": "off", … }` and sets a cookie.
2. `POST /session` with `username` and `password` signs in and returns the user and a **new** token.
3. Send the token as `X-CSRF-Token` with every `POST`, `PATCH` and `DELETE`.
4. Browsers should send `X-Expected-Session` with the `sessionId` from the first two answers on every other request. If the browser was signed in again since, as someone else or as the same person, the answer is `409 session_changed` and nothing happens.
5. If `user.mustChangePassword` is true, an administrator set the password. Until then, everything except steps 1, 2 and 6 answers `403 password_change_required`.
6. `DELETE /session` signs out. `POST /session/password` changes your own password and ends your other sessions.

With `microsoft` set to `on` or `test`, a browser can also go to `/signin/microsoft` (not under the base path). It comes back to `/?signin=done`, signed in, or to `/?signin={reason}`. `/signin/microsoft?extend=true` extends a session with `fromMicrosoft` before its `expiresAt` and comes back to `/?extend=done` or `/?extend={reason}`. Reasons: `cancelled`, `unavailable`, `busy`, `failed`, `wrong_tenant`, `no_role`, `not_in_directory`, `blocked`, `directory_stale`, `link_conflict`, `outdated`, `other_person`, `session_over`, `limit_reached`.

## Endpoints

| Endpoint | Who | Purpose |
|---|---|---|
| `GET /tickets` | Everyone | List. Requesters get their own tickets only |
| `POST /tickets` | Everyone | Create. Only staff may send `priority`, `requesterId`, `assigneeId`, `deviceReference`. Staff must send `requesterId` |
| `GET /tickets/counts` | Everyone | Numbers for the queue views |
| `GET /tickets/{id}` | Everyone | Details. `staff` is `null` for requesters |
| `PATCH /tickets/{id}` | Staff | Change status, priority, assignee, device reference |
| `GET /tickets/{id}/events` | Everyone | Timeline, newest first, 50 at a time. `before={entry id}` gets older ones |
| `POST /tickets/{id}/comments` | Everyone | `{ "body": "…", "internal": false }`. Internal notes are for staff |
| `GET /activity` | Everyone | The 10 latest entries you may see |
| `GET /people/assignable`, `GET /people/requesters?q=` | Staff | People to choose from |
| `GET /integrations` | Staff | Connections to other products, and products without one. `limitReachedAt` is the last time an event had to wait. `eventsAllowed` is false if this server refuses all events, also from a connection with `enabled` true. Then making a connection, making a key and turning one on answer `409 events_off`. Turning off and retiring still work |
| `GET /connections` | Administrators | Connections with the time of the key and of the last event |
| `POST /connections` | Administrators | `{ "type": "monitor", "name": "…" }`. **The only answer with the key**, together with the next one |
| `POST /connections/{id}/key` | Administrators | `{ "version": 1 }`. A new key. The old one ends at once |
| `PATCH /connections/{id}` | Administrators | `{ "version": 1, "enabled": false }`. Turns it off or on |
| `DELETE /connections/{id}?version=1` | Administrators | Retires it for good. Its tickets and their history stay |
| `POST /events` | A program with the key of a connection | [Events from BearFrame Monitor](#events-from-bearframe-monitor) |
| `GET`, `POST /users`, `PATCH /users/{id}`, `POST /users/{id}/password` | Administrators | Accounts. `GET` takes `q` for name and username, `page` and `pageSize`. Changes and password resets need the `version` from the list. Your own role, access and password cannot be changed here. `source` says who decides about an account, `canSignIn` whether there is a way to sign in for its kind |
| `GET /directory` | Administrators | State of the directory: last good run, end of access, the 10 latest runs, and `waiting`, the run that needs an approval |
| `GET /directory/runs/{id}/changes` | Administrators | Everything a run changed or would change, in pages |
| `POST /directory/runs/{id}/approve` | Administrators | Applies exactly the list of this run, now. `409 run_outdated` if there is a newer one or something changed, `409 directory_off` if the connector is turned off on this server |
| `GET /certificate` | Administrators | When the HTTPS certificate ends, and whether a newer file could not be used |
| `GET /audit` | Administrators | Sign-ins, refusals and account changes |
| `GET /meta`, and without the base path `/health/live`, `/health/ready`, `/openapi/v1.json` | No sign-in | Operation |

Staff means agents and administrators.

## Lists

`GET /tickets?state=open&assignee=none&sort=priority&page=1&pageSize=50`

- `state`: `open`, `inProgress`, `waiting`, `resolved`. `active=true` leaves out resolved tickets.
- `priority`: `urgent`, `high`, `normal`, `low`. `type`: `incident`, `request`.
- `category`: `network`, `hardware`, `access`, `software`, `workplace`.
- `assignee`: `me`, `none` or a person's ID.
- `q`: up to 120 characters, found in title and number, and for staff also in the requester's name.
- `sort`: `updated` (default), `newest`, `priority`, `subject`.
- `pageSize` is at most 100, and a list ends after 20,000 rows.

## Changing a ticket

`PATCH` needs the `version` from `staff.version`. Fields you leave out stay as they are.

```json
{ "version": 3, "state": "resolved" }
```

- If someone changed the ticket since, you get `409 concurrent_change` and nothing is changed. Load the ticket again.
- `unassign: true` removes the assignee. An empty `deviceReference` removes the reference.
- `staff.allowedStates` lists the next possible states. A resolved ticket can only go back to `open`.
- Comments do not change the version.

## Errors

Errors are problem details with a stable `code`. If the same request can work later, `Retry-After` says after how many seconds.

```json
{ "status": 409, "code": "concurrent_change", "detail": "Someone else changed this ticket. Reload it and try again." }
```

| Status | Codes |
|---|---|
| 400 | `validation_failed`, `bad_request`, `csrf_invalid`, `event_invalid`, `contract_version_unsupported` |
| 401 | `unauthenticated`, also when access was taken away during the request (a change can have been saved then, only its answer is held back), `sign_in_failed`, `key_invalid` |
| 403 | `forbidden`, `password_change_required`, `field_not_allowed`, `cross_origin` |
| 404 | `not_found`, also for tickets you may not see |
| 409 | `concurrent_change`, `session_changed`, `username_taken`, `last_administrator`, `run_outdated`, `directory_off`, `name_taken`, `event_conflict`, `events_off` |
| 413, 415, 429 | `too_large`, `unsupported_media_type`, `rate_limited`, `ticket_limit`, `note_limit` |
| 422 | `transition_invalid`, `subject_invalid`, `text_invalid`, `name_invalid`, `assignee_invalid`, `requester_invalid`, `reference_invalid`, `password_wrong`, `password_same`, `password_rejected`, `own_access`, `own_password`, `directory_account`, `type_invalid`, `observed_in_future` |
| 500, 503 | `internal_error`, `unavailable`, `too_slow`, `not_ready` |

## Events from BearFrame Monitor

A program hands in what it has seen, and gets back which ticket that became. **Nothing comes in until an administrator makes a connection:** without one, the address answers `404` like any unknown one. So far only for BearFrame Monitor on this PC, with made-up data. A server that was not started for this PC only (`TicketWeave__EventsFromThisPc`) always answers `404`, whatever key is sent.

An administrator creates the connection under **Integrations** and enters two things in Monitor: the address of the page, for example `http://127.0.0.1:7463`, and the key, which is shown once.

```
POST {address}/api/v1/events
Authorization: Bearer tw_...
Content-Type: application/json
```

No cookie, no `X-CSRF-Token`, no redirects. The key can do nothing else, and nobody signed in can use this address.

### The event

```json
{
  "contractVersion": 1,
  "eventId": "monitor-7f3a:incident:101:opened",
  "externalReference": "monitor-7f3a:incident:101",
  "subject": "Web shop is down",
  "description": "The check http-status failed three times.",
  "type": "incident",
  "priority": "high",
  "category": "network",
  "observedAt": "2026-12-24T12:00:00Z",
  "assetReference": "LAB-WEB-01",
  "context": { "hostname": "LAB-WEB-01", "check": "http-status" }
}
```

| Field | Rule |
|---|---|
| `contractVersion` | `1` |
| `eventId` | One for each message. **The same one at every new try**, with exactly the same content |
| `externalReference` | One for each outage. The same in the message about its beginning and its end. One reference gives one ticket |
| `subject` | One line, 1 to 120 characters |
| `description` | 1 to 10,000 characters, may have line breaks and tabs |
| `type` | `incident` or `request` |
| `priority` | `urgent`, `high`, `normal`, `low`. Counts for a new ticket only |
| `category` | `network`, `hardware`, `access`, `software`, `workplace`. For a new ticket only |
| `observedAt` | When it happened, with time zone: `Z` or an offset such as `+01:00` at the end. Without one it is refused. May be long ago, but not in the future |
| `assetReference` | Optional name of the device |
| `context` | Optional, up to 10 short texts of one line and 1 to 200 characters, with the keys `hostname`, `operatingSystem`, `check`, `severity`, `vulnerability`, `application`, `applicationVersion` |

- `eventId`, `externalReference` and `assetReference` have up to 128 characters: letters, digits and `. _ : # -`, starting with a letter or digit. They are shown as text and never opened.
- **An `eventId` or `externalReference` is never used for anything else again,** also not after the sender was installed anew and counts from 1. Otherwise a new outage ends up in an old ticket. So put the ID of the installation in front, as in the example.
- **UTF-8 without BOM, at most 16 KB.** Shorten and clean texts before the message is stored, because a refused one stays refused.
- **Names count letter by letter.** Unknown, repeated and missing fields are refused, also `SUBJECT` instead of `subject`. For `type`, `priority` and `category` send exactly one of the names above: no capitals, no list, no number.
- **Control characters** other than line breaks (`\n`, `\r\n`) and tabs are refused, wherever they are in a text. That includes vertical tab, form feed, U+0085, U+2028 and U+2029. Half of a surrogate pair is refused too. Some programs replace it with U+FFFD while sending, and that is an ordinary character.
- **The end of an outage** is a second event with the same `externalReference` and its own `eventId`. There is no field for it, so `subject` and `description` have to say it. It becomes an internal note at the same ticket. The ticket stays open until a person closes it.
- Send the messages about one outage in their order. If they arrive in another one, it is still one ticket, and the note says that it arrived late. If both could not be sent before, send both.
- An event about a ticket that people have closed becomes a note there as well. It does not open the ticket again.

### The answer

`200` means stored. All three outcomes are a success.

```json
{
  "outcome": "created",
  "ticketNumber": "TK-1001",
  "ticketId": "019b4f0e-7c1d-7d6a-9a3e-2f1c5b8d4e60",
  "ticketPath": "/?ticket=019b4f0e-7c1d-7d6a-9a3e-2f1c5b8d4e60"
}
```

- `outcome`: `created` (a new ticket), `added` (a note at a known one) or `repeated` (this event was here before, nothing was done).
- `ticketPath` belongs to the address that the administrator entered. Put the two together for a link, and never take an address from elsewhere. Whoever opens it has to sign in to Tickets.

Everything else is an [error](#errors) with a `code`. **The rule for the sender:**

1. `Retry-After` in the answer: send the same event again after that many seconds.
2. No answer, `408`, or a status from 500: send it again with growing pauses. It may have been stored already, and then the answer is `repeated`.
3. Everything else: stop, keep the message and show the `code` to an administrator.

| Status | `code` | What it means | Sender |
|---|---|---|---|
| 429 | `ticket_limit` | Too many **new** tickets within an hour. News about outages that have a ticket still gets through | Wait for `Retry-After`, up to an hour, with everything about new outages |
| 429 | `note_limit` | Too many notes at the ticket of **one** outage within an hour. All other outages go on | Wait for `Retry-After`, up to an hour, with everything about this outage |
| 429 | `rate_limited` | More than 60 messages in a minute, or too many wrong keys | Wait for `Retry-After`, up to a minute, with everything |
| 422 | `observed_in_future` | `observedAt` is more than 5 minutes ahead of the clock here | Wait for `Retry-After`, up to an hour. Show that the clocks differ |
| 500, 503 | `internal_error`, `unavailable`, `too_slow`, or no `code` | Tickets cannot store it at the moment | Try again with growing pauses |
| 401 | `key_invalid` | No key, a wrong or replaced one, or the connection is turned off. Always the same answer | Stop everything and show it. Go on when an administrator enters a new key. One try an hour is fine as well, because the connection may be turned on again |
| 404 | `not_found` | There is no connection at all, this server takes no events, or it is not the address of Tickets | The same as 401 |
| 400 | `contract_version_unsupported` | Tickets speaks another version | Stop everything. One of the two needs an update |
| 400 | `event_invalid` | Breaks a rule above | Stop this message |
| 409 | `event_conflict` | This `eventId` came before with other content | Stop this message |
| 413, 415 | `too_large`, `unsupported_media_type` | Over 16 KB, or not sent as JSON | Stop this message |
| 400 | None | The address has a name in it that Tickets does not know. Use `127.0.0.1`, or with HTTPS the name of the certificate | Stop everything |

Without HTTPS only `127.0.0.1` and `localhost` work. With HTTPS it is the name in the certificate, and the sender has to trust the CA of the lab. Never skip that check.

### Try it

Windows PowerShell, with a made-up key. The text is sent as bytes, because this version of PowerShell would not send it as UTF-8.

```powershell
$address = "http://127.0.0.1:7463"
$key = "tw_00000000000000000000000000000000_this-key-is-made-up-and-does-not-work-anywh"
$message = @{
  contractVersion = 1; eventId = "monitor-7f3a:incident:101:opened"; externalReference = "monitor-7f3a:incident:101"
  subject = "Web shop is down"; description = "The check http-status failed three times."
  type = "incident"; priority = "high"; category = "network"
  observedAt = (Get-Date).ToUniversalTime().ToString("o"); assetReference = "LAB-WEB-01"
  context = @{ hostname = "LAB-WEB-01"; check = "http-status" }
} | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri "$address/api/v1/events" -Headers @{ Authorization = "Bearer $key" } `
  -ContentType "application/json" -Body ([Text.Encoding]::UTF8.GetBytes($message))
```

### Limits and rules here

- The product's identity comes from its connection and never from the event.
- One connection may make 30 new tickets within any 60 minutes (`TicketWeave__ConnectionTicketsPerHour`). Nothing is stored about an event that has to wait, so it can come again as it is. Agents and administrators see a message on every page while this happens.
- One ticket gets 20 notes within any 60 minutes (`TicketWeave__ConnectionNotesPerHour`), also if it is closed. An event that is `repeated` does not count. Here too, nothing is stored about an event that has to wait.
- A later event changes neither status nor priority. The newest `observedAt` decides which device and context are shown.
- **New key** keeps the connection and its tickets. A new connection does not know the tickets of an earlier one, so an open outage would get a second ticket.
- A ticket never starts an installation, a remote session or any other action elsewhere.
