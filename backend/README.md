# Server guide

Details about the server of BearFrame Tickets. In the code it is called TicketWeave. **The first start, step by step, is in the [README](../README.md#quick-start).** This page has the rest: accounts, backup, HTTPS, connections and tests.

It is an early alpha for one PC and made-up data. Read [Before you use it](../README.md#before-you-use-it) and the [threat model](docs/threat-model.md) first.

- API: [docs/api-contract.md](docs/api-contract.md) and [docs/openapi.json](docs/openapi.json)
- Licenses of the packages in the server: [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
- Tested on Windows 11 with Docker Desktop 4.91 (Docker 29.8) and Microsoft Edge

Run all commands in PowerShell in the folder `backend`.

## Settings for the start

Set them in the same PowerShell window **before every** `docker compose` command. They are gone when you close the window.

| Setting | Default | Purpose |
|---|---|---|
| `$env:TW_PORT` | `7463` | Port on this PC |
| `$env:TW_LAB_DIR` | `%LOCALAPPDATA%\TicketWeave\lab` | Folder with the database passwords |
| `$env:TW_IMAGE` | `ticketweave-server:lab` | Name of the image that is built |
| `$env:COMPOSE_PROJECT_NAME` | `ticketweave-lab` | Name in front of containers and volumes. Another name is a second, separate installation |

To run two installations next to each other, change all four.

## Accounts

Administrators open **Accounts** in the sidebar to create people, change their name, role or access, and set a new password. **Generate** makes a random one. Passwords are shown only in the dialog that sets them, so pass them on in person. **Whoever gets a password this way has to choose an own one at the next sign-in**, and can do nothing else before that. The sample accounts and the first administrator are not asked.

Everyone can change their own password with **Password** at the bottom of the sidebar. That signs them out everywhere else.

| Role | Can do |
|---|---|
| Requester | Create tickets and see only their own |
| Agent | See and work on all tickets, including internal notes |
| Administrator | Same as an agent, and manage accounts |

A new role, new password or blocked access ends all sessions of that person at once. If the last administrator's password is lost, the only way back in is a reset.

## Active Directory and Microsoft sign-in

**Both are in the code, both are off, and neither is ready for you.** They exist to be tested. Please do not connect a real directory or a real Entra ID tenant.

| Part | What it does | What it was tried with |
|---|---|---|
| Directory connector | Brings people and roles from Active Directory. Read only, encrypted (LDAPS) | A throwaway Samba directory, and one Windows Server 2025 in the maintainer's test network, with about a dozen made-up people |
| Sign in with Microsoft | Entra ID in place of a password here | A small made-up sign-in server. **Never the real Microsoft.** With the supplied Docker setup it could not work, because the server has no way to the internet |

`npm.cmd run test:directory` and `npm.cmd run test:entra` in the main folder start the throwaway servers, run the tests and remove everything. The settings are in [compose.directory-test.yaml](compose.directory-test.yaml) and [compose.entra-test.yaml](compose.entra-test.yaml), the risks and limits in the [threat model](docs/threat-model.md#directory-connector).

**To turn the directory connector off,** remove its container and start the server without the file that adds it. That file also has the switch `TicketWeave__DirectoryEnabled`, which is off without it. From then on:

- The server closes every list unread, also one that was handed in before or that waits for an approval. Turning the connector on again does not bring it back. Only a new list counts.
- **The rights that people already got from the directory stay for up to 24 hours** after the last good list was handed in (`TicketWeave__DirectoryMaxAgeHours`). Then they end by themselves, also in open sessions. To end them earlier, block the person under **Accounts**.
- The accounts and their tickets stay. Nobody can sign in to such an account with a password.

## Tickets from BearFrame Monitor

On the page **Integrations**, only Monitor can be connected. The other names there are placeholders for apps that are not published or do not exist yet.

BearFrame Monitor is a separate app and is not published yet. When Monitor on this PC sees an outage, it can make a ticket here. When the outage is over, the same ticket gets an internal note. It stays open until a person closes it. **For made-up data only.** The supplied setup allows an administrator to make a connection. Until somebody does, the address for events answers like an unknown one, and nothing can come in. This server only receives. It opens no connection to Monitor or anything else.

**Only on this PC.** `docker compose up` without `-f` also reads [compose.override.yaml](compose.override.yaml), and only that file allows events (`TicketWeave__EventsFromThisPc`). Without it, the server refuses every event, also with the key of an older connection. Then nobody can make a connection either, and **Integrations** says why. One from before can still be turned off or retired. Do not use that file for a server that other computers can reach.

1. As an administrator, open **Integrations** and choose **New connection**.
2. Copy the key. **It is shown only once.**
3. Enter the key and the address of this page in Monitor.

- **Turn off** stops the key until you turn it on again. **New key** ends the old one at once and keeps the connection, so open outages keep their tickets. **Retire** is for good. Tickets and their history always stay.
- **At most 30 new tickets within an hour** for each connection. After that, Monitor has to wait and sends them later. Agents and administrators see a message on every page while that happens. `TicketWeave__ConnectionTicketsPerHour` on the server changes the number.
- **At most 20 notes within an hour** at the same ticket. More of them have to wait as well (`TicketWeave__ConnectionNotesPerHour`).
- **If the key gets into wrong hands,** make a new one. Whoever has it can make false tickets and add internal notes to tickets of this connection, also to closed ones. For that they need the reference of the outage, which can be guessed. Then they also learn the number of the ticket and can change which device and details are shown there. They cannot read what is in a ticket, change its status, priority or text, or reach tickets that did not come from this connection.

What Monitor sends is described in [docs/api-contract.md](docs/api-contract.md#events-from-bearframe-monitor).

## HTTPS

Optional, off by default, and still for this PC only. It was tried in the maintainer's test network of virtual machines, but **this version is not meant to be reached from other computers**.

```powershell
powershell -ExecutionPolicy Bypass -File .\lab\new-certificate.ps1
docker compose -f compose.yaml -f compose.https.yaml up -d --wait
```

The script makes a small certificate authority of your own and a certificate for `tickets.lab.test`, in `%LOCALAPPDATA%\TicketWeave`. The authority can only vouch for names under `lab.test`. **Keep its folder `ca` to yourself, and do not make this PC trust it.** So your own browser cannot open that address without a warning, and does not know the name either. For now, keep using `http://127.0.0.1:7463` and let `npm.cmd run test:https` do the checking.

- **Renew:** run the script again. The certificate lasts 90 days, and the server uses the new one within a minute, without a restart. Administrators see a reminder in the app 30 days before the end.
- **A new file that cannot be right** (expired, other name, wrong key, a missing certificate in between) is not used. The app and the server log say so. One that is only valid later is used when its time comes. Whether a certificate was revoked is not checked.
- **Expired:** a running server goes on, but browsers refuse it. After a restart it does not start. Run the script, then `docker compose -f compose.yaml -f compose.https.yaml up -d --wait`.
- **Events from Monitor** are off with the command above, because it does not name the file that allows them. For this PC only, put `-f compose.override.yaml` before `up`.
- **HSTS:** browsers are told for one day at a time to use only HTTPS for this name (`TicketWeave__HstsDays`).
- **Another CA:** replace `server.crt` (your certificate first, then the ones in between), `server.key` and `ca.crt` (the CA that browsers trust) in the folder `tls`.
- **Switching between HTTP and HTTPS** means signing in again. A session from before does not end by that. Whoever switches back within 8 hours may still be signed in there.

## Update

**This is the first public version, so no update to a newer one has been tried. A later version may need a fresh start.** If its changelog says that an update works, make a backup first, see below. Unpack the new version into its own folder and run there:

```powershell
docker compose build
docker compose up -d --wait
```

With HTTPS, add `-f compose.yaml -f compose.https.yaml` to the second command as well, and `-f compose.override.yaml` if you use it.

The database is adapted on the way. There is no way back to an older version except with the backup.

## Back up and restore

The backup contains all tickets, notes and password hashes. It is not encrypted, so keep it to yourself. The app has no button for backups.

```powershell
New-Item -ItemType Directory -Force artifacts | Out-Null
docker compose exec -T db pg_dump -U tw_owner -Fc -f /tmp/tw.dump ticketweave
docker compose cp db:/tmp/tw.dump .\artifacts\ticketweave.dump
docker compose exec -T db rm /tmp/tw.dump
```

If a step fails, still run the last line, so that no copy stays in the container.

**To restore,** use the folder of the version that you want to go on with. `setup` has to be done and the image has to be built.

```powershell
powershell -ExecutionPolicy Bypass -File .\restore.ps1 -Backup .\artifacts\ticketweave.dump
```

If it says **Done**, start the server as usual:

```powershell
docker compose up -d --wait
```

- [The script](restore.ps1) first restores the backup into a second database and brings it to this version there. Only if all of that works, it stops the server and puts that database in the place of the present one, completely or not at all.
- **If anything fails, it says "Nothing was replaced"** and why. Your present tickets are still there, and the server runs again if it ran before.
- **The database from before stays** under the name `ticketweave_before_` and the time, until you delete it. No restore deletes it. The script lists all of them, with the command for each. They are as private as the present one.
- Every restore needs space for one more database, and only deleting gives it back.
- **Only one restore at a time.** A second one stops at once and changes nothing. If a restore was killed, or the PC was turned off, just run it again.
- **Use only backups that you made yourself.** A backup can contain commands, and they run with all rights in the database container.

**Make a new key for every connection after a restore** (Integrations, **New key**). The backup brings back the keys of its time, also those that were replaced or retired since. It contains only their hashes, so nobody can read a key in it. Tickets that Monitor made after the backup are gone, and Monitor does not send them again.

Everyone has to sign in again. Accounts are as they were at the time of the backup, so block people again who were blocked since. The files in `%LOCALAPPDATA%\TicketWeave\lab` are not part of the backup. With new ones, a restored database works too, and accounts keep their passwords.

## Stop and reset

**To stop.** Tickets and accounts stay, and `docker compose up -d --wait` starts everything again:

```powershell
docker compose down
```

**To delete everything and begin again.**

> **Warning: the next block deletes all tickets, notes, accounts and database passwords. Nothing brings them back except a [backup](#back-up-and-restore).** Do not paste it if you only want to stop.

```powershell
docker compose down --volumes
Remove-Item -Recurse "$env:LOCALAPPDATA\TicketWeave\lab"
```

Then run `docker compose run --rm setup` and start as in the [quick start](../README.md#quick-start). Always run both lines of the block: new database passwords do not open an old database.

## Test

See [CONTRIBUTING.md](../CONTRIBUTING.md#run-the-tests).

## Measured

On 2026-12-23, on one PC, release build, one request at a time, PostgreSQL in Docker. The ticket table also held ten history entries per ticket. These are not production numbers. Repeat them with `$env:TW_MEASURE = "<file>"` and `dotnet test`.

| Request | 10,000 tickets, median | 100,000 tickets, median | Answer size |
|---|---|---|---|
| Newest 50 tickets | 4 ms | 7 ms | 21 KB |
| Search by word | 10 ms | 18 ms | 21 KB |
| Search by number | 14 ms | 7 ms | up to 5 KB |
| All by subject, page 100 | 18 ms | 50 ms | 21 KB |
| Queue counts | 4 ms | 16 ms | 0.1 KB |
| One ticket with timeline | 7 ms | 6 ms | 4 KB |

Search by number is faster with more tickets because PostgreSQL then switches to the search index.
