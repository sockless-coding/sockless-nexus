# Sockless Nexus

A self-hosted inventory of every device in a home lab: what it is, what it is connected to, and whether it is still there. Part of the Sockless suite, with [Sockless Gate](https://github.com/sockless-coding/sockless-gate) and [Sockless Port](https://github.com/sockless-coding/sockless-port).

**Early work.** So far there is sign-in, users and an audit log, and no devices yet. See [docs/plan.md](docs/plan.md) for where it is going and [docs/STATUS.md](docs/STATUS.md) for where it is.

## Run it

Needs Docker with Compose.

1. In `deploy/`, copy `.env.example` to `.env` and fill in `DB_PASSWORD` and `NEXUS_SETUP_CODE`.
2. Run `docker compose up -d --build` in that folder.
3. Open <http://localhost:8090> on the same machine and create the first administrator with the setup code.

From other machines it only works over HTTPS, through a reverse proxy such as Sockless Gate: set `NEXUS_HOSTNAME`, and `NEXUS_ADDRESS` when the proxy runs on another machine. Keep it on the LAN and never expose it to the internet.

## Sign-in through a provider

Optional. Users can sign in through an OpenID Connect provider such as Keycloak, Authentik, Authelia or Microsoft Entra ID. Local accounts keep working next to it.

1. At the provider, register an application with a client secret and the redirect address `https://<NEXUS_HOSTNAME>/signin-oidc`.
2. Let it send the user's groups in a claim named `groups`. If it uses another name, set `OIDC_ROLE_CLAIM`.
3. In `.env`, uncomment `COMPOSE_FILE` and the `OIDC_` lines and fill them in. You need at least one of the three groups.
4. If the provider's certificate comes from a CA of your own, put the CA certificate (PEM) in `secrets/ca/`.
5. Run `docker compose up -d`. The sign-in page now has a second button.

The provider decides the role, each time someone signs in. Sessions last at most 12 hours. To end access at once, turn the user off under **Users**. Changing devices always needs a local Admin account, because Nexus asks for the password again, and for two-factor sign-in.

## Read the inventory from another program

Under **Users > Programs**, an Admin makes a token for each program. It can only read.

- `GET /api/v1/devices` gives all devices that are not retired
- `?ip=192.0.2.10` or `?mac=00:00:5e:00:53:01` gives those with that address. It can be more than one

Send the token as `Authorization: Bearer <token>`.

## Develop

Needs the .NET 11 SDK and Docker.

- `run.bat` starts a database and the app at <http://localhost:5090>. The setup code is `development-setup-code`.
- `dotnet test` runs the tests against a throwaway PostgreSQL.
- New migration: `dotnet tool restore`, then in `src/Sockless.Nexus`: `dotnet ef migrations add <Name> -o Common/Migrations`

Licence: MIT.
