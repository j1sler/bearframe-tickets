# Threat model and known limitations

This is an early alpha for one PC with fictional data. A large part of the code was written with AI tools. It has automated tests, and a second AI model (OpenAI Codex) reviewed the source in four rounds on 2026-12-23. The directory connector and the Microsoft sign-in were reviewed three more times each, HTTPS and the closed networks twice on 2026-12-24. The fixes of each last round were tested but not reviewed again. The events from BearFrame Monitor were reviewed on 2026-12-24 by another Claude model (Sonnet), **not by a different model family**. That is not a security guarantee. **No qualified person has audited it**, and there was no penetration test. Both would be needed before anybody uses it for real work.

## What it protects

Tickets often contain things people would not say in public, and internal notes are written on the assumption that the requester never sees them. The two most important rules are therefore: **requesters reach only their own tickets**, and **nothing reveals an internal note to them**, not even a changed time or count.

```mermaid
flowchart LR
  B[Browser] -- "loopback, HTTP or HTTPS" --> O[Door]
  O -- "passes on, no secrets" --> S[Server and web page]
  S -- "restricted role" --> DB[(PostgreSQL)]
  M[migrate and seed commands] -- "owner role" --> DB
  I[BearFrame Monitor, only with a connection] -- "may only hand in events" --> O
  C[Directory connector, off by default] -- "may only hand in a list" --> DB
  C -- "LDAPS, read only" --> AD[Active Directory]
  B -- "signs in, off by default" --> E[Entra ID]
  S -- "exchanges the code" --> E
```

## Threats and controls

"Removed" means: the control was taken out of a copy of the code, and at least one test failed.

| Threat | Control | Tested |
|---|---|---|
| Reading someone else's ticket | Lists, details, search, counts and activity share one filter. Another person's ticket gives the same answer as one that does not exist | Yes, removed |
| Internal note leaks | Visibility follows from the kind of entry and is also checked by the database. Requesters have their own "updated" time. Staff fields are one separate block that is empty for them | Yes, removed. All answers are compared before and after a note |
| Requester acts as agent | Role is read from the database on every request, and again inside the transaction of every change. An endpoint without a policy is denied. Fields a role may not set are refused | Yes, removed. Every endpoint is compared with a role table written by hand |
| Forged requests from other websites | Token on every write, SameSite=Strict cookie, no CORS, only known host names, and browser requests from other origins are refused before they count toward a limit | Yes, removed |
| Two people use one browser | Every request of the page names the sign-in it was opened for. The server refuses it if the cookie is from another one, and the page is replaced with nothing left of the previous one | Yes, in the browser: another person, the same person with a new role, delayed answers |
| Stolen or old session | Sessions are checked in the database. Sign-out, a new password, a new role and disabling end them at once, also for requests that are already running. 8 hours at most. See [When access ends](#when-access-ends) | Yes, removed. Every address that reads, stopped before and after it read its data |
| Guessing passwords | At least 14 characters, lockout after 5 failures for 5 minutes, also when guesses arrive at the same moment, 10 sign-ins per minute and address, 60 from all addresses together. All failures look the same | Yes. Response times differ slightly, see below |
| Script or SQL in text | Shown as plain text, Content Security Policy without inline code, parameters in every query, wildcards escaped | Yes, in the browser too |
| Two people change one ticket | Version check on the page's version and again in the database | Yes, removed. Ten races for one ticket |
| Rewriting history | The server's database role can add timeline and audit entries but not change or delete them. It cannot delete tickets or accounts | Yes |
| Losing the last administrator | Nobody can change their own role or access, and two administrators cannot remove each other at once | Yes |
| Two administrators with different knowledge | Every change of an account names the version it was based on. An outdated one is refused | Yes |
| Repeated or false events from other products | Unique event IDs, content hash, one ticket per external item, strict contract, nothing before an administrator makes a connection. See below | Yes, removed. With made-up events |
| References used as links | Only letters, digits and `. _ : # -`. Never opened or fetched | Yes |
| Overload | 64 KB per request, 100 rows per page, 5 seconds per query, 600 requests and 60 writes per minute and user, 64 requests at once | Sizes and rates yes. The query time limit was not triggered in a test |
| Secrets in logs | No request bodies, SQL or database messages in logs. Fixed list of audit details | Yes, for passwords and note text |
| Access from the network | Loopback only: the published port is bound to 127.0.0.1. The server refuses plain HTTP on other addresses. The database is not published | Yes |
| A taken-over server sends data out | Server and database are in internal networks. They reach each other, but neither the internet nor this PC. Only the door has a port, and it has no secrets and cannot reach the database | Yes, seen from inside the containers, with a program on this PC that the door could reach and they could not |
| An administrator uses the first password of someone else | It has to be changed at the first sign-in, and again after a reset. Until then the server refuses everything else | Yes, every endpoint, removed |
| Someone listens or changes data on the way | HTTPS with TLS 1.2 or 1.3, optional. Unusable certificates are not used. HSTS | Yes, expired, other name, other key, damaged, unknown CA, missing certificate in between. Removed |
| Someone steals the key of the lab CA | It can only vouch for names under `lab.test`, and nothing here makes a computer trust it | Yes, removed. Checked with .NET. Edge accepts the right name, but was not tried with a wrong one |

## When access ends

Access ends with a sign-out, a block, a new password, a new role, after 8 hours, or when rights from the directory run out. From then on:

- **A new request gets nothing.** The server reads session and role from the database at the start of every request.
- **A change that is already running is not saved,** unless it was complete before. It looks again inside its transaction and holds the session and the account until the end.
- **A read that is already running gets no data.** After it has read everything and before anything is sent, the server looks at the session and the role once more. This is one common place for the whole API, so a new address is covered as well. It also holds for "not found" and for the answer to a change. Such a change can be saved, but the person sees only that the access has ended.
- **What is not promised:** an answer that passed this last look is sent, even if the access ends in the same moment. Usually that is a few milliseconds, on a slow connection longer. It holds only data from a time when the access still counted. What a browser has shown or stored already cannot be taken back.
- **Not covered,** because they say nothing about tickets or other people: `GET /session` (your own name and role), the version, and the health checks.

The last look costs about 1 ms for each request, measured on one PC with 10,000 tickets (for example 3 ms before and 4 ms after for a timeline). It waits for no lock. The difference between somebody else's ticket and one that does not exist stayed the same.

## Events from BearFrame Monitor

The supplied setup (`docker compose up` without `-f`) allows an administrator to make a connection. Until somebody does, the address answers like an unknown one. "Tested" means the real server with a program in the place of Monitor, in `EventTests.cs` and `ConnectionTests.cs`. **Monitor itself was not part of these tests.**

| Threat | Control | Tested |
|---|---|---|
| Another computer hands in events, for example with a stolen key | The server takes events only with a setting that one file for this PC contains. Missing or misspelled, it counts as no. With a value that is neither true nor false, the server does not start. Without it, the answer is the same as for an unknown address, before any key is looked at, and nobody can make a connection, make a key or turn one on. | Yes, removed. With older connections and their right keys, and with the real containers |
| Someone steals a key | It can hand in events for one connection. It reads no tickets, changes nothing but the notes, device and details at tickets of this connection, and opens no session. An administrator ends it at once | Yes, removed. Ten other addresses, alone and together with a cookie |
| Someone finds a key in the database, a backup or a log | Only a SHA-256 hash is stored. The key has 256 random bits, so there is nothing to guess. It is shown once and never written to a log | Yes, removed. All tables, answers and logs searched |
| Guessing a key | Compared in constant time. No key, a wrong, old or turned-off one all get the same answer. 10 wrong ones per minute, address and connection, 60 in total | Yes, removed, except the constant time |
| A signed-in person or another website makes events | The cookie is not read at that address, and the key nowhere else. No CORS. Requests from other websites are refused | Yes, removed |
| A key is turned off while its event is written | The connection is locked and looked at again before anything is written | Yes, removed, in both orders |
| A flood of outages | One ticket per outage, 30 new tickets an hour and connection, 20 notes an hour and ticket, 60 messages a minute. The sender is told when to come back. For new tickets, staff see a message, and it is in the log once an hour while it lasts | Yes, removed. Ten at the same moment, and five hours without a break |
| A busy or broken program keeps people from signing in | Its requests have counts of their own | Yes, removed |
| Harmful or endless text | 16 KB, one fixed shape with exact names, only UTF-8, no control characters except line breaks and tabs. Shown as text, never as a link. Long notes are cut | Yes, removed, in the browser too |
| A false clock | An event without a time zone is refused. One from the future waits. One from the past says when it was observed. The hourly limit ignores tickets from a clock that was ahead | Yes, removed |

**Limits**
- **Whoever has a key can write false outages,** 30 tickets an hour, and 20 notes an hour at each ticket of the connection, also at closed ones. With many tickets, only the 60 messages a minute limit the notes. Everything in an event is a claim by the other product.
- **Whoever has a key and knows or guesses the reference of an outage** learns the number of its ticket and can change which device and details are shown there.
- **Notes that have to wait are not in the log.** The 20 that got in are visible at the ticket.
- **A server that is taken over can now make connections and turn them on.** Before, its database role could not. It still cannot give a connection another account, rename it or delete it.
- **The setting is a statement, not a measurement.** The server cannot see how Docker publishes its port, and behind Docker the address of the caller does not tell. Whoever sets it to true for a server that others can reach opens the address to them.
- **On this PC all programs are one address.** One that keeps sending wrong keys can hold up Monitor for a minute at a time. Nothing gets lost by that.
- **A restored backup brings back old keys,** see the [server guide](../README.md#back-up-and-restore).
- **Not encrypted without HTTPS,** like the passwords of people. Both stay on this PC.
- **A key does not end by itself.** The page shows how old it is.
- **Letters that change the direction of a line** are allowed, as in tickets from people. They can make a title look different.

## Directory connector

Off by default. **Use it only with the throwaway test directory.** "Tested" means `smoke-directory.mjs` with the real container, or the tests that log in with the connector's own database account.

| Threat | Control | Tested |
|---|---|---|
| Someone with rights in the directory takes over TicketWeave | A directory account can never be an administrator or have a password here. The database refuses it for everyone, also for its owner | Yes |
| Someone takes over the connector | It has no port. Its database login can hand in a list and read whether it was accepted. It cannot read or change accounts, the log, times or approvals. A false list still has to pass the checks and limits of the server | Yes, 22 direct attempts and 14 forged lists |
| Fake domain controller | LDAPS only, checked against your CA and the host name. Settings that weaken this stop the start | Yes: other CA, other name. Another CA also with a real Windows Server |
| Someone gets another person's account through a name | Linked by permanent ID only. A name that exists here is a conflict | Yes, also a deleted and newly created person with the same name |
| A mistake or an attack in the directory changes many rights | More than 3 people and more than 20 % within 24 hours, for losses and for new agents, or nobody left: an administrator has to approve. That applies exactly the list that was shown | Yes: small steps, dilution by new people, another kind of loss, a newer list, 1,101 people |
| Too many or outdated lists | At most five wait, each up to 8 MB. Only the newest counts, and one that arrives late is refused | Yes |
| Part of the directory looks like all of it | Every page is needed. Missing or double values, a second domain, a change while reading or more than 10 minutes make the whole list fail | Partly. Paging and missing group in the real container, the rest in unit tests |
| A list is still waiting when the connector is turned off | The server takes lists only with a setting that the file with the connector contains. Off otherwise. It then closes every list unread, refuses approvals and removes the names. That also holds after it is turned on again | Yes, removed. Also with the real containers |
| Connector or directory stands still | Rights from the directory end 24 hours after the last good list was handed in, also in the middle of a change. Those people can no longer be chosen for tickets either | Yes |
| Names that change the meaning of a search | Escaped | Yes |

**Limits**
- **Turning the connector off does not end rights at once.** What people got from the directory stays for up to 24 hours after the last good list. An administrator can block them earlier.
- **An agent sees all tickets.** Whoever controls the directory or the connector can make up to 3 people a day agents without an approval, or 20 % if that is more. Every one is in the log.
- **A block in the directory counts from the next run**, by default within 15 minutes. If that run needs an approval, it counts from the approval, or after 24 hours at the latest.
- **If the clock of the server is set back,** rights from the directory last longer by that much.
- **Two people who swap their usernames** stay a conflict until one of them has another name for one run.
- **Not tested:** several domains, and directories with more than 1,100 people in the groups. With a real Windows Server 2025 only in the maintainer's own test network: a dozen people, nested groups, one ordinary day of changes, a wrong password and another CA. Paging, the safety stop and the 24 hours were tested without it.

## Microsoft sign-in

Off by default. **Use it only with the throwaway sign-in server.** "Tested" means a server in `EntraTests.cs` that lies on request, or `smoke-entra.mjs` in a real browser. **No real tenant was ever contacted**, so differences between our copy and the real Entra ID are unknown.

| Threat | Control | Tested |
|---|---|---|
| Forged, changed or foreign token | Signature with the published key, only RS256, issuer, audience, time, one-time value, and our own check of tenant and person. Unsigned tokens are refused, although Microsoft's package would accept them here | Yes, 19 flaws. Tenant and signature check removed |
| Someone from another organization | One tenant, given as an ID. Settings that mean "every organization" stop the start | Yes |
| Someone gets another person's account | Recognized by tenant and object ID only. Linked to the directory by Windows security ID of the configured domain only. Name and email decide nothing. A second or changed ID is refused | Yes, removed |
| Someone blocked in the domain comes back as a cloud account | With a domain set, nobody without a matching ID gets in, unless `CloudOnlyPeople` is on | Yes |
| Someone becomes administrator | Two roles only, and the database refuses the third | Yes |
| You are lured into someone else's account | The answer counts only in the browser that asked, once. Other websites cannot start the sign-in | Yes, removed |
| You are sent to a false website | The way back is always our own start page. Reasons in the address are fixed words | Yes |
| Another person extends your session | Only the same person can, only while it lasts, 8 hours at most | Yes, removed |
| An older answer from Microsoft arrives after a newer one and brings back a role | The time of the newest decision is stored for a day, also if nobody got in with it. Older or equal ones cannot give more | Yes, for agents, requesters, people from the directory, people who are blocked here and people without an account |
| Settings change, for example another tenant, and old sessions go on | A session belongs to the settings under which it began and ends for good at the first start with others. Links from another domain do not count | Yes, five changes and back, with restarts |
| Microsoft is slow and fills up the server | Trips to Microsoft have a small number of places of their own | Yes |
| Tokens or names in logs | Tokens are not kept. The package's own log is off, only the kind of error is written | Yes |

**Limits**
- **A block or a lost role in Entra ID counts within an hour**, when the session has to be extended. The account of someone only Entra ID knows stays on the lists until that person tries to sign in again.
- **Guests of the tenant can sign in** if someone gives them one of the two roles there.
- **The order of answers depends on the clocks at Microsoft.** If one of their servers takes a role away and its clock is ahead, a new role from another one counts only after that time, two minutes at most. How exactly their times are is not known. If the database fails while a decision is saved, it is lost and the sign-in fails.
- **If the browser closes the page exactly while a sign-in with Microsoft comes back,** other open tabs hear nothing. A visible one checks within 30 seconds, every other one when it is opened again.
- **Clearing the screen comes before keeping text.** If another tab reports a sign-in and this one cannot tell who is signed in, it empties itself, and text that was not sent is lost.
- **Signing out here does not sign out of Microsoft.** The page says so. Microsoft is asked to let people choose an account, but someone else at the same PC could choose yours if you are still signed in there.
- **With `CloudOnlyPeople` on, a missing Windows ID means a second account.** Check that Microsoft sends it before you turn this on.
- **A conflict between accounts can only be solved in the database.** There is no button to remove a link, for example after someone's Entra ID account was made anew.
- **The app secret is a file**, readable for whoever can read the lab folder.
- **If your PC's clock is far behind,** the warning before the end of a session comes too late.

## Passwords

Passwords are stored only as hashes: PBKDF2 with HMAC-SHA512, 220,000 rounds and a random 128-bit salt, made by ASP.NET Core Identity. The number follows the [OWASP Password Storage Cheat Sheet](https://cheatsheetseries.owasp.org/cheatsheets/Password_Storage_Cheat_Sheet.html). OWASP prefers Argon2id, which .NET does not include. Hashes from before the increase (100,000 rounds) keep working and are renewed at the next sign-in. Until then, that account answers faster than others.

## Personal data

- **From the directory and Microsoft:** name, username and permanent IDs. About people who were refused, only a hash, the role and the time. That is removed at the first later sign-in after a day. Nothing else is stored, also no list of groups and no email field. For people only Entra ID knows, the username usually looks like an email address.
- **Stored:** names, usernames, password hashes, ticket text, and who changed what and when.
- **Not stored:** email addresses, phone numbers, IP addresses or browser details. Identity's columns for the first two exist but stay empty.
- An unknown username at sign-in is not recorded, because people sometimes type a password there.
- Nothing is deleted automatically, and there is no function to erase one person's data.

## Known limitations

- **The PC and the database owner are trusted.** Anyone with your Windows account or access to Docker can read and change everything, including history. Audit entries are not chained or copied elsewhere.
- **Nothing is encrypted at rest**: database, backups, and in Docker the keys that protect cookies.
- **HTTP on loopback is not encrypted.** Browsers also send cookies for `127.0.0.1` to every port, so another local web program could receive the session cookie. HTTPS works with your own certificate and then uses `Secure` and `__Host-` cookies. See [HTTPS](../README.md#https).
- **Traffic between server and database is not encrypted.** It stays on an internal Docker network.
- **No multi-factor login for local accounts and no recovery by email.** With Microsoft, their rules apply.
- **An administrator can always set a new password** for someone else and sign in with it. The person notices, because their own one stops working, and it is in the log.
- **Lockout can be misused** to keep someone from signing in for a few minutes. Existing sessions go on.
- **In Docker on this PC all browsers appear as one address**, so the sign-in limit is shared. Limits are counted in memory and start again with the server.
- **If the connection breaks during sign-in,** an unused session can stay in the database until it expires after 8 hours. Nobody has its cookie.
- **A tab without connection keeps what it shows.** If the server cannot be reached and the browser blocks messages between tabs, a tab is cleared only at its next successful request.
- **All agents see all tickets.** There are no teams or private queues.
- **Ticket numbers are consecutive.** A requester can estimate how many tickets exist. This is accepted, because short numbers are useful on the phone.
- **Response times differ slightly.** Measured medians: 137 ms for a wrong password and 131 ms for an unknown username, 2.9 ms for someone else's ticket and 2.4 ms for one that does not exist. With many attempts this could reveal whether a username exists. The sign-in limit makes that slow, and ticket IDs cannot be guessed in practice.
- **A hidden note could in theory be noticed by the time of a reply.** Every change of a ticket by staff locks it until it is saved, usually for a very short time. A requester who writes to the same ticket in exactly that moment waits. The wait is the same for a note, a reply and a new status, but after a note nothing new is visible. So a wait without a visible change would hint at a note or at another hidden change. In a trial with 379 replies for each case, with and without a note at about the same moment, no difference could be measured (median 7 ms each). Reading never waits.
- **Whoever has the server's database password can add false history** and read everything. The rights only prevent changing and deleting it.
- **Requesters see the names of agents** who work on their tickets.
- **The state of disabled people is not cleaned up.** Their tickets stay assigned until someone changes that.
- **The door can reach the internet,** because Docker Desktop publishes no port otherwise. It holds nothing worth sending. The usual Docker switch against outgoing connections had no effect here when tried.
- **The real Microsoft sign-in would not work in this setup,** because the server cannot reach the internet.
- **The door keeps a place for up to 3 minutes** if nothing happens on a connection. Whoever opens 512 of them can keep others out for that long.
- **Many addresses together can use up the 60 sign-ins per minute** and keep others from signing in with a password for that time. Open sessions go on.
- **The key of the certificate is not encrypted.** Whoever can read the folder can pretend to be this server.
- **The security log has gaps.** It holds sign-ins, sign-outs, refusals, and changes to accounts, connections and the directory. It does not say who read or searched which ticket, who asked for a ticket that is not theirs (they only get "not found"), or that somebody was stopped by a limit. It has no addresses. What is done directly in the database or with `setup`, `migrate` and `seed` is not in it. Changes to tickets are in the timeline of the ticket instead. There is no page for the log, only `GET /audit` for administrators.
- **There is no backup function.** Backups are made by hand, and a script restores them. See the [server guide](../README.md#back-up-and-restore). A backup file is not encrypted.
- **`setup` prints the first password on the screen,** and `seed` prints 17. They stay in the history of that window. The first administrator is not asked to change it.
- **The database passwords are plain text files** in `%LOCALAPPDATA%\TicketWeave\lab`. Any program that runs as you can read them.
- **Nothing is signed, and there is no SBOM.** The base images are pinned by their digest, the packages by lock files. The Ubuntu packages `libldap2` and `openssl` are not pinned.
