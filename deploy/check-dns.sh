#!/usr/bin/env bash
# Checks that DOMAIN and www.DOMAIN (from deploy/.env) point to THIS server before Caddy asks Let's Encrypt for a
# certificate. Run it on the server before the first `docker compose up`:
#   bash /opt/boekhouding/deploy/check-dns.sh
# Why: Let's Encrypt allows only 5 failed validations per hostname per hour. If the DNS still points to the registrar's
# parking page (or an old AAAA/IPv6 record points elsewhere), every Caddy retry counts as a failure.
# Exit code 0 = ready; 1 = not ready (the output says which record to fix).
set -uo pipefail
cd "$(dirname "$0")"
DOMAIN=${1:-$(grep -E '^DOMAIN=' .env 2>/dev/null | head -1 | cut -d= -f2-)}
[ -n "$DOMAIN" ] || { echo "No DOMAIN: set it in deploy/.env or pass it: bash check-dns.sh example.nl"; exit 1; }

# The server's own public addresses (a STRATO VPS has its public IPv4/IPv6 directly on the network card).
mine=$( { ip -o addr show scope global 2>/dev/null | awk '{print $4}' | cut -d/ -f1; hostname -I 2>/dev/null | tr ' ' '\n'; } \
  | grep -v '^$' | sort -u)
fail=0
check() { # check <hostname> <ahostsv4|ahostsv6> <label>
  local got; got=$(getent "$2" "$1" | awk '{print $1}' | sort -u)
  if [ "$2" = ahostsv6 ]; then got=$(grep ':' <<<"$got" | grep -v '^::ffff:' || true); fi
  if [ -z "$got" ]; then
    if [ "$3" = A ]; then echo "FAIL  $1 has no A record. Add one with this server's IPv4 address."; fail=1
    else echo "ok    $1 has no AAAA record (IPv4 only is fine)."; fi
    return
  fi
  local ip
  for ip in $got; do
    if grep -qxF "$ip" <<<"$mine"; then echo "ok    $1 $3 -> $ip (this server)"
    else echo "FAIL  $1 $3 -> $ip, which is NOT this server. Change or delete this $3 record."; fail=1; fi
  done
}
for host in "$DOMAIN" "www.$DOMAIN"; do check "$host" ahostsv4 A; check "$host" ahostsv6 AAAA; done

echo
if [ "$fail" = 0 ]; then
  echo "DNS is ready. Start the app: cd /opt/boekhouding && docker compose -f deploy/compose.yaml up -d --build"
else
  echo "DNS is not ready yet. Fix the records above in the registrar's DNS settings and try again later"
  echo "(changes can take up to 24 hours). Server addresses: $(echo $mine)"
fi
exit "$fail"
