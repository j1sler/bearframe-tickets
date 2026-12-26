# Testing and contributing

This is an early alpha. So far it was only used on the maintainer's own PC. The most useful thing you can do is to try the [quick start](README.md#quick-start) and say where it went wrong or was hard to understand.

**Use made-up data only,** also in screenshots. Issues are public: no passwords, no real names, no addresses of your network, no file paths with your name.

- [Send a test result, a bug or an idea](https://github.com/j1sler/bearframe-tickets/issues/new/choose)
- [ROADMAP.md](ROADMAP.md) says what is planned
- Security problems: [privately, please](SECURITY.md#report-a-problem)

## Good things to try

1. The quick start, from the download to the first ticket.
2. An internal note as an agent, then the same ticket as its requester. **If you find any trace of the note, please [report it privately](SECURITY.md#report-a-problem).** That is the most important fault you can find.
3. Stop, start again, and look whether everything is still there.
4. Firefox, Chrome, a screen reader, or only the keyboard. The automatic tests use Edge only.

## Change something

Please open an issue before larger changes. Fixes, tests and clearer texts are always welcome.

Please keep these rules:

- Nothing may show an internal note to a requester, not even a changed time or count.
- As supplied, only the same PC can reach the server, and the server opens no connection by itself.
- Nothing from another product comes in until an administrator makes a connection for it.
- No usage data, and no real names or data in code, tests and pictures.

By contributing, you agree that your work is published under the [MIT license](LICENSE). The name BearFrame, the bear and the app icons are not under it, see [BRAND.md](BRAND.md).

### Where things are

The app is called TicketWeave in the code.

| Path | What |
|---|---|
| `*.tsx`, `style.css` | The page (React, TypeScript, Vite). `main.tsx` is the start |
| `source.ts` | What the screens know. `demo.ts` fills it in the demo, `api.ts` with the server |
| `backend/src` | The server (ASP.NET Core, PostgreSQL) |
| `backend/tests` | Tests of the server |
| `smoke*.mjs` | Tests in a real browser |
| [docs/design.md](docs/design.md) | Colors, shapes and widths of the page |
| [backend/README.md](backend/README.md) | Server guide |

**The version** is in `package.json` only. Change it with `npm.cmd version <version> --no-git-tag-version`.

### Work on the page

With a running server, `npm.cmd run dev:api` in the main folder serves the page from source on port 5173 and passes requests on to the server on port 7463. The demo uses port 5173 too, so stop it first.

### Run the tests

You need Node.js 22, Docker Desktop, Microsoft Edge and, for `dotnet`, the [.NET SDK 10.0.4xx](https://dotnet.microsoft.com/download). Run `npm.cmd ci --ignore-scripts` once in the main folder.

| Folder | Command | What it covers |
|---|---|---|
| Main folder | `npm.cmd run build` | Types and a build of the demo |
| Main folder | `npm.cmd test` | The demo in Edge. The demo has to run in another window (`npm.cmd run dev`) |
| `backend` | `dotnet test` | The server with a throwaway PostgreSQL in Docker |
| Main folder | `npm.cmd run test:api` | The whole workflow in Edge, port 7473 |
| Main folder | `npm.cmd run test:directory` | The directory connector with a throwaway Samba, port 7474 |
| Main folder | `npm.cmd run test:entra` | Microsoft sign-in with a made-up sign-in server, ports 7475 and 7476 |
| Main folder | `npm.cmd run test:restore` | Interrupted setup, and restoring good and bad backups, two at once and after a run was killed. About 7 minutes, port 7503 (`$env:RESTORE_PORT`) |
| Main folder | `npm.cmd run test:https` | Encryption and closed networks, then two of the tests above over HTTPS, ports 7473 and 7475 to 7477 |

- The browser tests make their own containers and remove them. They build the image `ticketweave-server:lab` anew. Set `$env:TW_IMAGE` to another name to keep the one you use.
- Another port for the demo: start it with `npx.cmd vite --host 127.0.0.1 --port 5183 --strictPort` and set `$env:DEMO_PORT = "5183"` for the test.
- Pictures of the tests go to `artifacts/`, which Git ignores.
- GitHub runs the build and `dotnet test` for every pull request, not the tests in the browser.
- After a change of the API, run `dotnet test` once with `$env:TW_UPDATE_OPENAPI = "1"` and look at the difference in `backend/docs/openapi.json`.
- A change of the tables needs, in `backend`, `dotnet tool restore --tool-manifest dotnet-tools.json` and `dotnet ef migrations add <Name> --project src\TicketWeave.Server --output-dir Data\Migrations`.
- The .NET SDK sends usage data to Microsoft by default. `$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"` turns that off. The test projects leave out the part of the test runner that does the same.
