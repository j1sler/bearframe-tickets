# Security

BearFrame Tickets is an early alpha by one person, for one PC and made-up data. **No independent person has audited it.** A large part of the code was written with AI tools, and the reviews so far were made by AI models. Tests and reviews do not prove that it is secure.

## Report a problem

Please do not write details in a public issue.

1. Open the **Security** tab of the [repository](https://github.com/j1sler/bearframe-tickets) and choose **Report a vulnerability**. Only you and the maintainer can see that report.
2. If that button is missing, open an issue that only says that you found a security problem. We will find a private way.

Helpful: the version, what somebody could do and what they need for it, and the steps. Please use made-up data. This is a spare-time project, so there is no promised time for an answer and no reward.

| Version | Security fixes |
|---|---|
| Latest release | Yes, as time allows |
| Older ones | No |

## How it is built

- **Only this PC can open the page.** Docker publishes one port, on `127.0.0.1`. The database has none.
- **Server and database have no way to the internet.** A small container in front passes connections on. It has no passwords and cannot reach the database.
- **The server decides who sees what,** at every request, with the role from the database. Requesters reach only their own tickets and never an internal note.
- **Passwords of people** are stored as hashes (PBKDF2 with HMAC-SHA512, 220,000 rounds, random salt). They need at least 14 characters. Five wrong ones lock the account for five minutes.
- **Sessions** end after 8 hours at most, and at once with a new password, a new role or a block. A request that is already running looks at the session again before it answers. [What exactly is promised](backend/docs/threat-model.md#when-access-ends)
- **The server's own database account** cannot change or delete the history of tickets or the security log.
- **Text is shown as text.** A Content Security Policy allows only scripts from the server itself.

The [threat model](backend/docs/threat-model.md) lists the threats we thought of, what is done against them and how that was tested.

## What it is meant to protect, and what not

| Meant to | Not meant to |
|---|---|
| Hide internal notes from requesters | Hide them from agents and administrators. They see all tickets |
| Hide a ticket from other requesters | Hide how many tickets exist. The numbers count up |
| Keep other computers out | Stop programs or people with your Windows account, administrator rights or access to Docker. They can read the database, the backups and the password files, and change everything |
| Show who changed what in a ticket | Prove anything against the owner of the PC, who can change the database |

## Known limits

- **No second factor,** no "forgot password", no e-mail.
- **The database is not encrypted.** Whoever can read the Docker volume `ticketweave-lab_db` can read all tickets, notes, names and password hashes. The same is true for a backup.
- **The passwords of the database** are plain text files in `%LOCALAPPDATA%\TicketWeave\lab`. `setup` and `seed` show passwords on the screen, and they can stay in the history of that window.
- **HTTP without encryption** between browser and server, on this PC only. A browser also sends the session cookie to other web programs on `127.0.0.1`. Do not run programs there that you do not trust. HTTPS is optional and little tested.
- **The security log has gaps.** It holds sign-ins, refusals, and changes to accounts and connections. It does not say who read or searched a ticket, and nothing about work done directly in the database. There is no page for it, only an address for administrators in the API.
- **An administrator can sign in as somebody else** after setting a new password for them. That person notices, because their own password stops working, and it is in the log.
- **No backup function.** There are only [commands to do it by hand](backend/README.md#back-up-and-restore).
- **No function to delete** a ticket or the data of one person. Nothing is deleted automatically.
- **Somebody can lock an account for a few minutes** with wrong passwords. Open sessions go on.
- **Active Directory, Microsoft sign-in and HTTPS** are off by default and were tried only against test servers.
- **Events from Monitor:** the supplied setup allows an administrator to make a connection. Until then, the address for events answers like an unknown one. After that, any program on this PC that has the key can hand in events. It was tried only with a test version of Monitor.

More are in the [threat model](backend/docs/threat-model.md#known-limitations).

## The download

- The files are **not signed**. Get them only from [Releases](https://github.com/j1sler/bearframe-tickets/releases) and compare the SHA-256:

  ```powershell
  Get-FileHash .\bearframe-tickets-0.1.0-alpha.1-source.zip | Format-List
  ```

  It has to be the number in `SHA256SUMS.txt`. This shows that the download is complete and the same as in the release. It does not prove who made it.
- You get source code and build it yourself. There is no list of components in a standard format (SBOM). The versions are in `package-lock.json`, `packages.lock.json`, `backend/Dockerfile` and `backend/compose.yaml`. Two Ubuntu packages are not pinned.
- The program sends no usage data. The build and the tests use Docker, npm, NuGet and the .NET SDK, which can send data to their makers.
