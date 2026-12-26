# BearFrame Tickets

**A small helpdesk for your own PC, where the team can talk inside a ticket and the requester never sees it.**

<p align="center">
  <img src="docs/images/hero.gif" width="100%" alt="Alex, an agent, opens a request about a VPN, writes an internal note for the team and then a public reply. After that you see the same ticket as Lena, who asked for help: she sees the reply, but not the note.">
  <br>
  <sub>Alex writes a note for the team and a reply for Lena. Lena opens the same ticket and sees only the reply. Recorded with the real server. All names and data are made up.</sub>
</p>

> **Early alpha (0.1.0-alpha.1). For trying out on one PC, with made-up data only.**
> Expect faults and lost data. No independent person has checked the security. Do not use it for real customers, employees, passwords or company systems, and never make it reachable from the internet or another network. [Read this first](#before-you-use-it).

- **Internal notes stay internal.** The server leaves them out before it answers a requester, so it does not depend on the page. Not even a changed time or a count gives a note away. [How this is checked](#internal-notes-stay-internal)
- **Hard to mix up.** While you write a note, the whole box changes: dashed line, lock, white button.
- **Everything in one history.** Replies, notes, status, priority and assignee, with name and time.
- **Two people, one ticket?** If somebody else changed the ticket first, you get a message and do not overwrite their change.
- **On your PC.** No cloud account. BearFrame Tickets itself sends no usage data.

**BearFrame** wants to make professional IT administration accessible to everyone, with small, self-hosted tools: simple, open, and useful alone or together. Tickets is one of them and needs no other. Endpoint, Monitor, Security and Remote are planned. None of them can be downloaded under this name yet.

Free, with the code under the [MIT license](LICENSE). [Quick start](#quick-start) · [Demo without a server](#demo-without-a-server) · [Not in this version](#not-in-this-version) · [Roadmap](ROADMAP.md) · [Security](SECURITY.md)

## Quick start

You need **Windows 11** and [Docker Desktop](https://www.docker.com/products/docker-desktop/), and it has to be running. Only this combination was tested. Please read [Before you use it](#before-you-use-it) first.

**1. Download.** Get `bearframe-tickets-0.1.0-alpha.1-source.zip` and `SHA256SUMS.txt` from [Releases](https://github.com/j1sler/bearframe-tickets/releases). Open PowerShell in the folder with the two files:

```powershell
Get-FileHash .\bearframe-tickets-0.1.0-alpha.1-source.zip | Format-List
Get-Content .\SHA256SUMS.txt
```

The two long numbers have to be the same. Capital and small letters do not matter. If they differ, delete the file. Then unpack it:

```powershell
Expand-Archive .\bearframe-tickets-0.1.0-alpha.1-source.zip -DestinationPath .
cd .\bearframe-tickets-0.1.0-alpha.1\backend
```

**2. Build and start.** Stay in this folder for all commands with `docker`.

```powershell
docker compose build
docker compose run --rm setup
docker compose up -d --wait
```

The first command builds the server on your PC. [What it downloads](#what-gets-downloaded). The second one makes the database passwords and shows **the password of the first administrator. It is shown only once,** so copy it now.

**3. Sign in.** Open <http://127.0.0.1:7463> and sign in as `admin` with that password.

**4. Load sample data, if you like.** It works only while there are no tickets yet:

```powershell
docker compose run --rm migrate seed
```

This adds 24 made-up tickets and 17 made-up people, and shows their passwords once. Reload the page.

**5. Make your first ticket.** Choose **New ticket** and enter a title. In the field **Requester**, type `admin` and choose **Administrator (admin)** from the list. Enter a description and choose **Create ticket**.

**See the best part yourself:** with the sample data, sign in as `alex.morgan`, open "VPN disconnects every few minutes" and add an internal note and a public reply. Then sign in as `lena.park` in a private browser window and open the same ticket.

### Stop, start again, remove

```powershell
docker compose down                  # stop. Tickets and accounts stay
docker compose up -d --wait          # start again
```

After a restart of the PC, start Docker Desktop and run the second line.

To remove everything, **including all tickets and accounts:**

```powershell
docker compose down --volumes
docker image rm ticketweave-server:lab
Remove-Item -Recurse "$env:LOCALAPPDATA\TicketWeave\lab"
```

Then delete the unpacked folder. Docker keeps what it downloaded for other projects. `docker builder prune` clears its build cache, but **for all your projects**.

### If something does not work

| What you see | What to do |
|---|---|
| `port is already allocated`, or another message about the port | Another program uses port 7463. Run `$env:TW_PORT = "7480"`, then the start command again, and open <http://127.0.0.1:7480>. Do this in every new PowerShell window |
| `dependency failed to start` at the first start | Probably `setup` was forgotten. Run `docker compose down`, then `docker compose run --rm setup`, then the start command |
| `already holds lab files` | `setup` came to its end before and showed the password. It changed nothing now. Just start. If the password of the administrator is lost, remove everything as above and begin again |
| `setup` was interrupted, or showed no password | Run `docker compose run --rm setup` again. It goes on where it stopped and shows a new password. Only that one counts |
| Something else | `docker compose logs server migrate db` shows the reason |

The names `ticketweave` and `lab` in files and commands are the old working names of this app. They mean the same program.

## Internal notes stay internal

| The agent sees the note and the reply | The requester sees only the reply |
|---|---|
| ![The ticket as Alex, an agent, sees it: the timeline has a public reply and an internal note with a dashed line and a lock](docs/images/ticket.png) | ![The same ticket as Lena, the requester, sees it: the timeline has the public reply and no trace of the note](docs/images/requester.png) |

<sub>The same ticket on the real server with sample data. All names are made up.</sub>

- **The server decides.** A requester never gets the note in an answer, whether they use the page or another program. The database also refuses to store a note that is marked as public.
- **How it is tested.** One test reads every address of the API that gives tickets to a requester. Then an agent writes a note, and the test expects exactly the same answers again. A new address fails this test until it is added.
- **What it does not protect against.** All agents and administrators see all notes, also in tickets they opened themselves. Anyone with your Windows account or access to Docker can read the database. Tests do not prove that there is no other way. The demo without a server has no accounts, so none of this applies there.

## What else works

![The queue of the demo: 24 made-up tickets with status, priority, assignee and filters](docs/images/queue.png)

<sub>From the demo, with made-up data.</sub>

<img src="docs/images/phone.png" width="240" align="right" alt="The queue of the demo in a window as narrow as a phone: each ticket is a card">

- Create, assign and resolve tickets, with status, priority, type and category
- Search, filters and quick views such as "Unassigned" and "Urgent"
- Three roles: requesters see only their own tickets, agents work on all of them, administrators also manage accounts
- Whoever gets a password from an administrator has to change it at the first sign-in
- The page fits windows down to a width of 320 pixels. It was tested in Edge on a PC, not on real phones. A phone cannot reach the server anyway, because only this PC can

The row of icons at the bottom left names other BearFrame apps. A click only shows a message. Tickets needs none of them.

On the page **Integrations** of the server, only Monitor can be connected. The other names there are placeholders for apps that are not published or do not exist yet.

### In the code, but not ready

The first three are off by default. **Tickets from Monitor are different:** the quick start allows an administrator to make a connection for Monitor on this PC. Until somebody does, the address for events answers as if it did not exist, and nothing can come in. All four were tried only against test servers. Please do not use them.

| Part | What it was tried with | What was never tried |
|---|---|---|
| People from Active Directory | A throwaway test directory, and one Windows Server 2025 in a private test network with about a dozen made-up people | A real directory of a company |
| Sign in with Microsoft Entra ID | A small made-up sign-in server | The real Microsoft. It cannot work with the supplied setup, because the server has no way to the internet |
| HTTPS | This PC, and virtual machines in a private test network | Any normal network |
| Tickets from BearFrame Monitor | A test program and a test version of Monitor, on the same PC. Monitor is not published yet | Everyday use |

Details are in the [server guide](backend/README.md).

### Not in this version

- No e-mail and no chat, neither to receive tickets nor to send messages. You have to look at the page
- No attachments and no pictures in tickets
- No automatic assignment and no deadlines (SLA)
- No templates and no @mentions
- No knowledge base and no reports
- No teams or private queues. Every agent sees every ticket
- No second factor for signing in, and no "forgot password"
- No backup button and no export. A [backup by hand](backend/README.md#back-up-and-restore) is possible
- No way to delete a ticket or the data of one person

[ROADMAP.md](ROADMAP.md) says what may come later. It is a plan, not a promise.

## Demo without a server

Good for a quick look. It has no accounts and no database, and **everything is gone when you reload the page**. You need [Node.js 22](https://nodejs.org/) and no Docker. Tested with 22.21.1 on Windows.

In the unpacked main folder, not in `backend`:

```powershell
npm.cmd ci --ignore-scripts
npm.cmd run dev
```

Open <http://127.0.0.1:5173/>. Press **Ctrl+C** in PowerShell to stop. If port 5173 is taken, start it with `npx.cmd vite --host 127.0.0.1 --strictPort --port 5183` and open <http://127.0.0.1:5183/>.

The page **Integrations** in the demo is a simulation. It shows functions that the server does not have.

To remove the demo, stop it and delete the folder.

## Before you use it

- **It is an early alpha.** Expect faults, missing functions and changes that need a fresh start. Data can be lost, and there may be no way to update from this version.
- **One PC, made-up data.** Not for production, not for real customers, employees, passwords or company systems. Never make it reachable from the internet or another network. As supplied, only this PC can open the page. Leave it like that.
- **Nobody independent has audited it.** A large part of the code was written with AI tools, and the reviews so far were made by AI models. Tests and reviews do not prove that it is secure.
- **What it tries to protect:** internal notes from requesters, and tickets from other requesters, on a PC whose owner you trust.
- **What it does not protect:** anything against people or programs with your Windows account, with administrator rights or with access to Docker. They can read and change everything.
- **Known weak points:**
  - There is no second factor.
  - The database is not encrypted, and neither are backups. Passwords of people are stored as hashes only, but the passwords of the database itself are plain files in your Windows profile.
  - Between browser and server there is no encryption unless you turn on HTTPS. It all stays on this PC.
  - The security log does not say who read a ticket, and there is no page to look at it.
  - An administrator can set a new password for somebody and sign in with it.
  - More are in [SECURITY.md](SECURITY.md#known-limits) and in the [threat model](backend/docs/threat-model.md#known-limitations).
- **The files are not signed.** The [SHA-256 check](#quick-start) shows that the download is complete and the same as in the release. It does not prove who made it.
- **Usage data.** BearFrame Tickets sends none. The tools around it are not ours: Docker Desktop, the .NET SDK, npm and your browser can send data to their makers. The build turns off the usage data of the .NET SDK inside Docker.
- **No support promise.** One person makes this in their spare time. There is no warranty, see the [license](LICENSE).
- **Independent.** This project is not connected to Microsoft, Docker or any other company whose product is named here.

## What gets downloaded

There is no ready image from us. `docker compose build` and the first start download these:

| From | What | Why |
|---|---|---|
| Docker Hub | `node:22-alpine` | Builds the page |
| Microsoft | `dotnet/sdk:10.0`, `dotnet/aspnet:10.0` | Builds and runs the server |
| Docker Hub | `postgres:17-alpine` | The database |
| npm, NuGet | The packages in the lock files | Page and server |
| Ubuntu | `libldap2`, `openssl` | For the Active Directory part and certificates |

The four images are pinned by their digest and need about 2.3 GB of disk space, plus the build cache. **After the build, the server and the database have no way to the internet.** A small third container passes your browser's connection on. It could reach the internet, but has no passwords and stores no data.

## Help out

Try it and [tell us what happened](https://github.com/j1sler/bearframe-tickets/issues/new/choose). "I did not understand step 2" helps as much as a bug. [CONTRIBUTING.md](CONTRIBUTING.md) has the details, also for people who want to change the code. Please report security problems [privately](SECURITY.md#report-a-problem).

| Where | What |
|---|---|
| [backend/README.md](backend/README.md) | Server guide: accounts, backup, HTTPS, settings |
| [backend/docs/threat-model.md](backend/docs/threat-model.md) | What is protected, how it was tested, and the limits |
| [backend/docs/api-contract.md](backend/docs/api-contract.md) | The API |
| [CHANGELOG.md](CHANGELOG.md) | Changes |

## License

The code is under the [MIT license](LICENSE). The name BearFrame, the bear and the app icons are not, and [BRAND.md](BRAND.md) says what you may do with them. Licenses of other people's work: [in the page](public/THIRD_PARTY_NOTICES.md) and [in the server](backend/THIRD_PARTY_NOTICES.md).
