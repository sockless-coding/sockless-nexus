#!/usr/bin/env bash
# Saves everything needed to rebuild this installation in one file. Nexus stays online.
#
#   ./backup.sh            writes to ./backups and keeps the newest 14 files
#   BACKUP_DIR=/mnt/nas KEEP=30 ./backup.sh
#
# The file contains passwords, and the keys to every device that Nexus reads. Keep it where only you can read it.
set -euo pipefail
cd "$(dirname "$0")"
umask 077

BACKUP_DIR="${BACKUP_DIR:-backups}"
KEEP="${KEEP:-14}"
PREFIX="${PREFIX:-sockless-nexus}"

fail() { echo "Backup failed: $*" >&2; exit 1; }
trap 'fail "line $LINENO. No backup was written."' ERR

[ -f .env ] || fail "there is no .env here. Run this in the deploy folder of a running installation."
docker compose exec -T db pg_isready -q -U nexus -d nexus || fail "the database isn't running. Start it with: docker compose up -d"

mkdir -p "$BACKUP_DIR"
work="$(mktemp -d "$BACKUP_DIR/.unfinished.XXXXXX")"
trap 'rm -rf "$work" "$work.tar.gz"' EXIT
mkdir "$work/config"

docker compose exec -T db pg_dump -U nexus -d nexus --format=custom > "$work/database.dump"

# Through the service itself: it knows the volume, and has the right user to read it.
docker compose --progress quiet run --rm --no-deps -T --entrypoint tar nexus -C /keys -cf - . > "$work/keys.tar"

for path in .env compose.yaml compose.oidc.yaml secrets; do
  if [ -e "$path" ]; then cp -R "$path" "$work/config/"; fi
done

# Read everything back before calling it a backup.
tables="$(docker compose exec -T db pg_restore --list < "$work/database.dump" | grep -c ' TABLE DATA ')"
[ "$tables" -ge 20 ] || fail "the database dump is incomplete."
grep -q '\.xml$' <<< "$(tar -tf "$work/keys.tar")" || fail "no encryption keys were found. Has Sockless Nexus been opened yet?"

sql() { docker compose exec -T db psql -U nexus -d nexus -tAc "$1" | tr -d '\r'; }
cat > "$work/about.txt" <<EOF
format=1
created=$(date -u +%Y-%m-%dT%H:%M:%SZ)
migration=$(sql 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY 1 DESC LIMIT 1')
devices=$(sql 'SELECT COUNT(*) FROM "Devices"')
sources=$(sql 'SELECT COUNT(*) FROM "Sources"')
EOF
(cd "$work" && sha256sum database.dump keys.tar > checksums.txt)

file="$BACKUP_DIR/$PREFIX-$(date -u +%Y%m%d-%H%M%S).tar.gz"
tar -C "$work" -czf "$work.tar.gz" about.txt checksums.txt database.dump keys.tar config
mv "$work.tar.gz" "$file"
echo "Saved $file ($(du -h "$file" | cut -f1), $(sed -n 's/^devices=//p' "$work/about.txt") devices)"

# Only files this script made, and never the one just written.
find "$BACKUP_DIR" -maxdepth 1 -type f -name "$PREFIX-[0-9]*-[0-9]*.tar.gz" | sort -r | tail -n "+$((KEEP + 1))" | while IFS= read -r old; do
  rm -f -- "$old"
  echo "Removed old backup $old"
done
