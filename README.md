# Sockless Nexus

A self-hosted inventory of every device in a home lab: what it is, what it is connected to, and whether it is still there. Part of the Sockless suite, with [Sockless Gate](https://github.com/sockless-coding/sockless-gate) and [Sockless Port](https://github.com/sockless-coding/sockless-port).

**Early work.** So far there is sign-in, users and an audit log, and no devices yet. See [docs/plan.md](docs/plan.md) for where it is going and [docs/STATUS.md](docs/STATUS.md) for where it is.

## Run it

Needs Docker with Compose.

1. In `deploy/`, copy `.env.example` to `.env` and fill in `DB_PASSWORD` and `NEXUS_SETUP_CODE`.
2. Run `docker compose up -d --build` in that folder.
3. Open <http://localhost:8090> on the same machine and create the first administrator with the setup code.

From other machines it only works over HTTPS, through a reverse proxy such as Sockless Gate: set `NEXUS_HOSTNAME`, and `NEXUS_ADDRESS` when the proxy runs on another machine. Keep it on the LAN and never expose it to the internet.

## Develop

Needs the .NET 11 SDK and Docker.

- `run.bat` starts a database and the app at <http://localhost:5090>. The setup code is `development-setup-code`.
- `dotnet test` runs the tests against a throwaway PostgreSQL.
- New migration: `dotnet tool restore`, then in `src/Sockless.Nexus`: `dotnet ef migrations add <Name> -o Common/Migrations`

Licence: MIT.
