#!/bin/sh
# Installs the agent as its real services, against a stand-in for Nexus on this machine, and checks that each of them gets through.
# Only for a throwaway machine or the CI: it needs root and systemd, and refuses where an agent is installed already.
# Usage: try-linux-agent.sh <program>
set -eu
program="$(realpath "$1")"
if [ -e /etc/sockless-nexus-agent ]; then echo "There is an agent here already."; exit 1; fi
work="$(mktemp -d)"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -subj /CN=localhost -keyout "$work/key" -out "$work/cert" -days 2 2>/dev/null
pin="$(openssl x509 -in "$work/cert" -noout -fingerprint -sha256 | cut -d= -f2)"
cat > "$work/nexus.py" <<'PY'
import http.server, ssl, sys
class Nexus(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        self.rfile.read(int(self.headers.get("Content-Length") or 0))
        body = b'{"intervalMinutes":15,"scanNetworks":[]}'
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)
server = http.server.ThreadingHTTPServer(("127.0.0.1", 8443), Nexus)
context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
context.load_cert_chain(sys.argv[1], sys.argv[2])
server.socket = context.wrap_socket(server.socket, server_side=True)
server.serve_forever()
PY
python3 "$work/nexus.py" "$work/cert" "$work/key" 2> "$work/log" &
nexus=$!
trap 'kill $nexus' EXIT
sleep 1
mkdir -m 700 /etc/sockless-nexus-agent
printf '{"Server":"https://127.0.0.1:8443","Pin":"%s","Credential":"made-up"}' "$pin" > /etc/sockless-nexus-agent/agent.json
chmod 755 "$program"
"$program" install
systemctl start --no-block sockless-nexus-agent-update sockless-nexus-agent-work
for path in report update work; do
    i=0
    until grep -q "POST /api/agents/$path " "$work/log"; do
        i=$((i + 1))
        if [ $i -gt 45 ]; then
            echo "Nothing came in at /api/agents/$path"
            journalctl -u 'sockless-nexus-agent*' --no-pager | tail -30
            exit 1
        fi
        sleep 1
    done
    echo "/api/agents/$path: arrived"
done
"$program" uninstall
