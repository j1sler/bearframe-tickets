# Changelog

## 0.1.0-alpha.1 (early alpha)

First public version. For trying out on one PC, with made-up data only.

- Tickets with status, priority, type, category, assignee and a history
- Public replies and internal notes. The server never sends a note to a requester
- Accounts for requesters, agents and administrators
- Search, filters and quick views
- One command, `docker compose run --rm setup`, prepares the first start
- `backend/restore.ps1` tries a backup first and only then replaces the present database
- A demo without a server
- Off by default and tried only against test servers: Active Directory, sign in with Microsoft Entra ID, HTTPS
- Tickets from BearFrame Monitor on the same PC, only after an administrator makes a connection. Tried only with a test version of Monitor

Known limits are in [SECURITY.md](SECURITY.md#known-limits). What is missing is in the [README](README.md#not-in-this-version).
