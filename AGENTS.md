# AGENTS.md - CSMSCLI

For coding agents working in this repository. What the CSMS is and how it is
used is in [README.md](README.md); how it works is in
[libs/CSMS/README.md](libs/CSMS/README.md). This file says only what an agent
gets wrong without being told.

## What is where

This repository is the command line that starts the CSMS, the tests against
real nodes, and the exact commits of the libraries it is built from. Nearly
all of the code is in the submodules below `libs/`.

| Path | What it is |
|---|---|
| `CSMSCLI/` | the program: `Program.cs` and little else |
| `InteropTests/` | the CSMS against the real charging station and the real local controller |
| `libs/CSMS/CSMS/` | the CSMS: OCPP, OCPI, web payments, charging tickets, its HTTP API |
| `libs/CSMS/CSMS/Frontend/` | its web interface: TypeScript, SCSS, lit-html, webpack |
| `libs/CSMS/CSMSTests/` | its tests |
| `libs/WWCP_Node/` | what every kind of node shares: configuration, accounts, log, certificates, the clock, the `@node/...` part of the frontend |
| `libs/WWCP_OCPP/`, `libs/WWCP_OCPI/` | the protocols |
| `libs/Hermod/`, `libs/Styx/` | HTTP, TLS, DNS, SSH, WebSockets; the foundation below them |
| `docs/` | concepts and how to run it under systemd |

A library with an `AGENTS.md` of its own has rules of its own. Read it before
changing anything there.

## Build

Needs the .NET 11 SDK, Node.js 22 or newer and, once per clone, the ISO 15118
schemas. Those are under a licence of ISO's that the user accepts, so do not
fetch them unasked:

```
bash libs/WWCP_ISO15118/tools/download-schemas.sh
```

```
dotnet build CSMSCLI.slnx -c Release
```

- The .NET build runs `npm ci` and webpack and embeds the result.
  `-p:SkipFrontendBuild=true` leaves that out.
- Every assembly carries the commit it was built from. Any uncommitted or
  untracked file in a repository stamps its assemblies `-dirty`, so keep
  scratch files outside the checkout.
- `./updateAndBuild.sh` pulls and moves submodules, and `--tips` moves every
  one to its newest commit. It is not a build command.

## Test

```
dotnet test libs/CSMS/CSMSTests/CSMSTests.csproj -c Release
dotnet test InteropTests/InteropTests.csproj -c Release
```

One test or class: add `--filter "FullyQualifiedName~ChargingTicketTests"`.

The .NET build runs none of the frontend's tests. In
`libs/CSMS/CSMS/Frontend`:

```
npm run typecheck
npm run typecheck:test
npm test
```

- A change in `libs/CSMS` needs CSMSTests, and the frontend's tests where it
  touches the frontend. A change of what goes over the wire needs InteropTests
  too. A moved submodule needs the suites of everything built on it.
- `.github/workflows/ci.yml` runs the node's tests, CSMSTests, InteropTests,
  the frontend and a smoke test. `nightly.yml` runs the whole solution. Green
  means both.
- Tests never reach the network. A new test takes its ports from `TestPorts`
  or `ClosedPort` of `WWCP_Node_TestKit`, and its files go to a directory of
  its own.
- Wait for what a test is about, not for a fixed time: these suites also run
  on busy machines.
- Report what was run, with numbers, and what was not.

## Rules of this code

- **Energy is never interpolated for billing.** A change of tariff needs a
  signed meter reading at that moment; without one it is a billing error that
  is logged, not a value that is estimated.
- **A running charge gets another tariff by itself only when it is cheaper.**
  A dearer one is given by hand or waits for the next charge.
- **The idTag of a charging ticket in OCPP 1.6 is longer than CiString20**, as
  `<EMSP>*<32 hex characters>`. That is on purpose; do not shorten it.
- **Say no to what is not done.** Never answer `Accepted` for something that
  did not happen.
- **No secrets in logs, exceptions or test output**: passwords, tokens, API
  keys, private keys. Card UIDs and ticket ids are masked, see
  `TicketIds.Masked`.
- **Every route of the HTTP API asks for a permission.** `CSMSAccessTests`
  lists them with the permission; a new route goes in there.
- **Files are written whole or not at all.** One that cannot be read is put
  aside as `*.unreadable` and said in the log, never overwritten.
- **A charging station is never held up** by a roaming partner that is slow
  or away: such work goes to the background and is tried again.
- **No inline styles and no inline scripts** in the web interface: the
  Content-Security-Policy drops them. Use a class and the stylesheet.
- **What every node has alike belongs in WWCP_Node**, and other programs are
  built on it. Change it there, not in a copy here.

## Style

- C#: follow the file you are in. `#region` blocks, aligned declarations,
  `String` and `Boolean` rather than `string` and `bool`, PascalCase
  parameters, XML documentation on what is public, the licence header on new
  files.
- Comments, documentation and log messages are in English, and say why.
- Keep a file's line endings and byte order mark. `*.sh` is always LF.
- What a user can notice goes into the README in the same change.

## Submodules and git

- Ask before committing or pushing. Never commit another's uncommitted work,
  and stage files by name, not with `git add -A`.
- A change in a library is two commits: one in the library, then one here that
  moves its pin. Push the library first: a pin nobody can fetch breaks every
  clone and CI.
- After checking out another commit: `git submodule update --init --recursive`.
  Do not run it over uncommitted work in `libs/`.
- Subject at most 62 characters, here starting with `CSMSCLI: `, body lines
  at most 72. A commit that moves pins names each
  library with its old and new commit and what changed, and which tests ran.
- This repository is public: no internal host names, credentials or customer
  data, in commit messages either.

## Files that are not source

A CSMS that has run from here leaves `accounts/`, `configuration.json`,
`certificates/`, `logs/` and more beside the solution. They belong to
somebody's installation: do not read secrets out of them, change, delete or
commit them. A new file or directory the CSMS writes there goes into
`.gitignore` in the same change. To try something, start with `--accounts`,
`--config` and `--port` pointing elsewhere.
