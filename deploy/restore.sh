#!/usr/bin/env bash
# Puts back a backup made by backup.sh, on this server or a new one.
#
#   ./restore.sh backups/sockless-nexus-20261218-030000.tar.gz
#
# It replaces the inventory, users, passwords and keys of this installation. What is there now is saved first. No device
# on the network is touched.
set -euo pipefail
cd "$(dirname "$0")"
umask 077

fail() { echo "Restore failed: $*" >&2; exit 1; }
trap 'fail "unexpected problem at line $LINENO."' ERR

assume_yes=
if [ "${1:-}" = --yes ]; then assume_yes=1; shift; fi
file="${1:-}"
[ -n "$file" ] || fail "name the backup file, for example: ./restore.sh backups/sockless-nexus-20261218-030000.tar.gz"
[ -f "$file" ] || fail "$file does not exist."

mkdir -p backups
work="$(mktemp -d backups/.restore.XXXXXX)"
trap 'rm -rf "$work"' EXIT
tar -C "$work" -xzf "$file" || fail "$file can't be read."
grep -qx 'format=1' "$work/about.txt" 2>/dev/null || fail "$file is not a Sockless Nexus backup, or comes from a newer version."
(cd "$work" && sha256sum --quiet -c checksums.txt) || fail "$file is damaged."
[ -f "$work/config/.env" ] || fail "$file contains no .env."

about() { sed -n "s/^$1=//p" "$work/about.txt"; }
echo "Backup of $(about created): devices $(about devices), sources $(about sources)."

setting() { if [ -f "$2" ]; then sed -n "s/^$1=//p" "$2" | tail -1 | tr -d '\r'; fi; }
# Nexus is published on an address of this server, which can be another one than in the backup.
address="${NEXUS_ADDRESS:-$(setting NEXUS_ADDRESS .env)}"
address="${address:-$(setting NEXUS_ADDRESS "$work/config/.env")}"
if [ -n "$address" ]; then
  [[ "$address" =~ ^[0-9.]+$ ]] || fail "NEXUS_ADDRESS '$address' is not an IPv4 address."
  if [ "$address" != 0.0.0.0 ] && command -v ip > /dev/null && ! grep -qF " $address/" <<< "$(ip -o addr)"; then
    fail "this server doesn't have the address $address. Give its own: NEXUS_ADDRESS=192.0.2.20 ./restore.sh $file"
  fi
fi

if [ -z "$assume_yes" ]; then
  echo "This replaces everything in this installation, including users and passwords."
  read -r -p "Type restore to continue: " answer
  [ "$answer" = restore ] || fail "cancelled, nothing was changed."
fi

# ---- Save what is here now ----
if [ -f .env ] && docker compose exec -T db pg_isready -q -U nexus -d nexus 2>/dev/null; then
  echo "Saving the current state first."
  PREFIX=before-restore ./backup.sh || fail "the current state could not be saved, so nothing was changed."
elif [ -f .env ] && [ -n "$(docker compose ps -aq db 2>/dev/null)" ]; then
  fail "there is an installation here, but its database isn't running, so it can't be saved first. Start it with 'docker compose up -d db', or remove it."
fi

# ---- Settings ----
cp "$work/config/.env" .env
if [ -n "$address" ]; then
  if grep -q '^NEXUS_ADDRESS=' .env; then sed -i "s/^NEXUS_ADDRESS=.*/NEXUS_ADDRESS=$address/" .env; else printf '\nNEXUS_ADDRESS=%s\n' "$address" >> .env; fi
fi
if [ -d "$work/config/secrets" ]; then mkdir -p secrets; cp -R "$work/config/secrets/." secrets/; fi

# ---- Data ----
docker compose stop nexus > /dev/null 2>&1 || true
docker compose --progress quiet up -d db
for _ in $(seq 60); do
  # Over the network: while a new database is being set up it only answers locally.
  if docker compose exec -T db pg_isready -q -h 127.0.0.1 -U nexus -d nexus; then ready=1; break; fi
  sleep 1
done
[ -n "${ready:-}" ] || fail "the database did not start. See: docker compose logs db"

sql() { docker compose exec -T db env PGOPTIONS=--client-min-messages=warning psql -q -v ON_ERROR_STOP=1 -U nexus -d postgres -c "$1"; }
sql 'DROP DATABASE IF EXISTS nexus_restored WITH (FORCE)'
sql 'CREATE DATABASE nexus_restored'
docker compose exec -T db pg_restore -U nexus -d nexus_restored --no-owner --exit-on-error --single-transaction < "$work/database.dump" \
  || fail "the database could not be loaded. The old one is still in place; start it with: docker compose up -d"

# Only now does anything old disappear.
sql 'DROP DATABASE IF EXISTS nexus WITH (FORCE)'
sql 'ALTER DATABASE nexus_restored RENAME TO nexus'
# An existing database volume still has the password from before.
docker compose --progress quiet up -d --force-recreate db
for _ in $(seq 60); do
  if docker compose exec -T db pg_isready -q -h 127.0.0.1 -U nexus -d nexus; then break; fi
  sleep 1
done
docker compose exec -T db sh -c "psql -q -v ON_ERROR_STOP=1 -U nexus -d nexus -v pw=\"\$POSTGRES_PASSWORD\"" <<< "ALTER USER nexus PASSWORD :'pw'" > /dev/null

docker compose --progress quiet run --rm --no-deps -T --entrypoint sh nexus -c "find /keys -mindepth 1 -delete && tar -C /keys -xf -" < "$work/keys.tar"

# ---- Start ----
docker compose --progress quiet up -d --wait --wait-timeout 120 || fail "everything was put back, but Sockless Nexus doesn't answer. See: docker compose logs nexus"
echo "Restored. Sign in with the users and passwords from the backup."
if ! cmp -s "$work/config/compose.yaml" compose.yaml; then
  echo "compose.yaml differs from the one in the backup, and was left as it is. If you had changed it yourself, look in the backup file."
fi
