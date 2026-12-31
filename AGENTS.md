# Agent instructions

Sockless Nexus is a self-hosted inventory of every device in a home lab, written in C# 15 on .NET 11 and ASP.NET Core. It collects from pfSense (over SSH), UniFi, Juniper, Proxmox, backup servers and its own agents, can change settings on those devices, and adds racks and floor maps. Licence: MIT.

## Every session

1. Read [docs/STATUS.md](docs/STATUS.md): what is done, what comes next.
2. Read the phase you are working on in [docs/plan.md](docs/plan.md), and "How it works" before changing the architecture.
3. At the end, tick the checkboxes in the plan and update `STATUS.md`.

Items marked "Proposed" or listed as open questions in the plan are not settled. Ask before building something that is expensive to change on an open one.

## Rules that must not be broken

- What a person entered is never overwritten by a source.
- A failed or partial collection never makes a device disappear. Only a complete snapshot can say something is missing.
- Sources never delete devices.
- An IP address or hostname never identifies a device. When matching is ambiguous, put it in the review list.
- Collecting never changes anything. Reading and changing are separate interfaces; a collector can't reach the changing one.
- A device is only changed through `Common/DeviceChange`, after a person confirmed the preview. Never from a schedule, a collector or an agent.
- Turning lights and plugs on and off through Home Assistant needs no preview: one press by an Operator or Admin, always recorded, and only for those that an Admin chose. When something depends on it, or an Admin marked it as important, it goes through the preview like everything else. Never from a schedule either.
- The first exception to "after a person confirmed" and "never from a schedule": updates of software on a machine with an agent may run on a schedule, under a rule that an Admin confirmed. Never installing or removing, and never an update that would remove something.
- The second and last: when the battery of a UPS runs low, machines with an agent shut down under a rule for that UPS that an Admin confirmed. Only on the word of the agent named in that rule, only while it says that the UPS runs on its battery, once per power cut, and never what Nexus or an Admin needs.
- Changes to a protected path (how Nexus or an Admin reaches a device) are refused.
- Values never become part of a command or script. Check them, then pass them as data (standard input, XML, JSON), or, for a checked package name, as an argument of its own without a shell. No command box in the UI.
- Never change a device on an untested version, or when its live state differs from the preview.
- Secrets are encrypted, never shown again, never logged, and only sent to the address they were entered for.
- The one exception: an Admin may download a backup of a device's configuration, with the secrets of that device in it, after confirming their password. Every download is logged. Pages keep hiding those secrets, and nothing else that Nexus stores as a secret can be downloaded.
- TLS verification is never switched off. Pin self-signed certificates, and SSH host keys.
- Every endpoint needs a signed-in user with a suitable role, unless the plan lists it as an exception. Enforce it on the server.

## Code structure: vertical slices

- One folder per area in `Features/`, one slice per action. A page, its handler and its validation sit together.
- Slices don't call each other. Share through the domain model, the database or an explicit event.
- No horizontal layers (`Services/`, `Repositories/`, `Managers/`). Move code to `Common/` only when several slices really need it.
- Vendor clients live in `Integrations/`. They return a snapshot and know nothing about devices or the database.
- Each slice has tests, including one for a user without the required role.

## Sibling projects

They are expected next to this repository.

- `../sockless-gate`: the closest example. Vertical slices, Razor Pages, PostgreSQL, sign-in, alerts. Look there before designing something it already has.
- `../sockless-port`: agents (enrolment, AOT build, image) and container management.
- `../sockless-guidelines`: the design guidelines.

## UI

Read `../sockless-guidelines/AGENTS.md` before any UI work and follow it: Sockless theme, **Workshop** variant, **web app** surface. If it isn't reachable, stop and ask instead of inventing a style.

- `wwwroot/css/workshop.css` is a verbatim copy of its tokens. Never edit it here.
- Racks, port layouts, topology, floor maps and change previews are not in the guidelines yet. Add them there first.
- Everything that can be dragged also works with a form and the keyboard.
- Self-host everything. No CDNs, inline scripts or inline styles.

## Commands

- Build and test: `dotnet build`, `dotnet test` (needs Docker; starts a throwaway PostgreSQL)
- Run for development: `run.bat`, then http://localhost:5090
- A made-up lab to collect from: `dotnet run --project dev/Sockless.Nexus.Fakes`, which prints addresses and secrets
- The agent as a native program: `docker build -f deploy/Dockerfile.agent --target binary --output . .`, or see what it reads with `dotnet run --project src/Sockless.Nexus.Agent -- show`
- New migration: `dotnet tool restore`, then `dotnet ef migrations add <Name> -o Common/Migrations` in `src/Sockless.Nexus`
- The whole thing in containers: see `README.md`

## Working conventions

- The repository is public. Real MAC addresses, IPs, hostnames, serial numbers, and which models and versions the owner runs stay out of it, also in fixtures, docs, commit messages and pull requests. Use documentation ranges (`192.0.2.0/24`, `example.com`).
- Check vendor endpoint and field names against the documentation for the version in use. Don't guess them.
- Never connect to the real lab without being asked, and never change anything on it. Assume every device in it is in production. Use the fixtures, fake servers and throwaway firewall VMs.
- Warnings are errors, nullable is on.
