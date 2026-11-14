#!/bin/bash
# v1.2 handoff voucher checks against a live server (uses its own sync).
# Vector values match tests/KeepmarkApi.Tests/HandoffTests.cs.
BASE="${BASE:-http://localhost:8080}"
V12="1.2.0"; V11="1.1.13"
PASS=0; FAIL=0
chk() { if [ "$2" = "$3" ]; then PASS=$((PASS+1)); echo "ok   $1";
  else FAIL=$((FAIL+1)); echo "FAIL $1: expected [$2] got [$3]"; fi }
J() { python3 -c "import json,sys; d=json.load(sys.stdin); print($1)"; }
tok() { python3 -c "import os,base64; print(base64.urlsafe_b64encode(os.urandom(${1:-32})).rstrip(b'=').decode())"; }
code() { curl -s -o /dev/null -w "%{http_code}" "$@"; }
H=(-H "Accept-Version: $V12" -H "Content-Type: application/json")
AUTH="5MgSvJvzkiItQgb54bdjmJXprBtSWLThiXDGISEiBRc"
AUTH_HASH="f00e72ccdcc85e56bacee9e012694482fd1b5abaf8d5b0f6d93e34b6198eacdc"

echo "--- capabilities ---"
chk "v12 caps handoff" "600" "$(curl -s -H "Accept-Version: $V12" "$BASE/info" | J "d['capabilities']['handoff']['defaultTtlSeconds']")"
chk "legacy info no caps" "False" "$(curl -s -H "Accept-Version: $V11" "$BASE/info" | J "'capabilities' in d")"

SYNC=$(curl -s "${H[@]}" -d '{"version":"1.8.0"}' "$BASE/bookmarks" | J "d['id']")
P=$(tok 64)

echo "--- create ---"
HID=$(tok)
chk "legacy create 404" "404" "$(code -H "Accept-Version: $V11" -H "Content-Type: application/json" -d "{\"handoffId\":\"$HID\",\"payload\":\"$P\"}" "$BASE/bookmarks/$SYNC/handoffs")"
R=$(curl -s "${H[@]}" -d "{\"handoffId\":\"$HID\",\"payload\":\"$P\"}" "$BASE/bookmarks/$SYNC/handoffs")
chk "create no code" "False" "$(echo "$R" | J "d['codeRequired']")"
chk "create expiresAt ms" "True" "$(echo "$R" | J "d['expiresAt'].endswith('Z') and len(d['expiresAt'])==24")"
chk "duplicate 409" "409" "$(code "${H[@]}" -d "{\"handoffId\":\"$HID\",\"payload\":\"$P\"}" "$BASE/bookmarks/$SYNC/handoffs")"
chk "ttl too long 400" "400" "$(code "${H[@]}" -d "{\"handoffId\":\"$(tok)\",\"payload\":\"$P\",\"ttlSeconds\":99999}" "$BASE/bookmarks/$SYNC/handoffs")"
chk "bad id 400" "400" "$(code "${H[@]}" -d "{\"handoffId\":\"short\",\"payload\":\"$P\"}" "$BASE/bookmarks/$SYNC/handoffs")"
chk "missing payload 400" "400" "$(code "${H[@]}" -d "{\"handoffId\":\"$(tok)\"}" "$BASE/bookmarks/$SYNC/handoffs")"
chk "unknown sync 401" "401" "$(code "${H[@]}" -d "{\"handoffId\":\"$(tok)\",\"payload\":\"$P\"}" "$BASE/bookmarks/0123456789abcdef0123456789abcdef/handoffs")"

echo "--- redeem (single use) ---"
chk "legacy redeem 404" "404" "$(code -H "Accept-Version: $V11" -X POST "$BASE/handoffs/$HID/redeem")"
chk "redeem payload" "$P" "$(curl -s "${H[@]}" -X POST "$BASE/handoffs/$HID/redeem" | J "d['payload']")"
R=$(curl -s "${H[@]}" -X POST "$BASE/handoffs/$HID/redeem")
chk "second redeem code" "HandoffNotFoundException" "$(echo "$R" | J "d['code']")"
chk "malformed id 404" "404" "$(code "${H[@]}" -X POST "$BASE/handoffs/nope/redeem")"

echo "--- code-protected ---"
HID2=$(tok)
chk "create with code" "True" "$(curl -s "${H[@]}" -d "{\"handoffId\":\"$HID2\",\"payload\":\"$P\",\"authHash\":\"$AUTH_HASH\"}" "$BASE/bookmarks/$SYNC/handoffs" | J "d['codeRequired']")"
HD=$(curl -s -D - -o /dev/null "${H[@]}" -d "{\"auth\":\"$(tok)\"}" "$BASE/handoffs/$HID2/redeem")
chk "wrong code 403" "403" "$(echo "$HD" | head -1 | awk '{print $2}')"
chk "attempts left 2" "2" "$(echo "$HD" | grep -i "x-handoff-attempts-left" | tr -d '\r' | awk '{print $2}')"
chk "right code wins" "$P" "$(curl -s "${H[@]}" -d "{\"auth\":\"$AUTH\"}" "$BASE/handoffs/$HID2/redeem" | J "d['payload']")"
HID3=$(tok)
curl -s -o /dev/null "${H[@]}" -d "{\"handoffId\":\"$HID3\",\"payload\":\"$P\",\"authHash\":\"$AUTH_HASH\"}" "$BASE/bookmarks/$SYNC/handoffs"
for i in 1 2 3; do LAST=$(code "${H[@]}" -X POST -d '{}' "$BASE/handoffs/$HID3/redeem"); done
chk "third miss 403" "403" "$LAST"
chk "locked then 404" "404" "$(code "${H[@]}" -d "{\"auth\":\"$AUTH\"}" "$BASE/handoffs/$HID3/redeem")"

echo "--- revoke + cap + cascade ---"
HID4=$(tok)
curl -s -o /dev/null "${H[@]}" -d "{\"handoffId\":\"$HID4\",\"payload\":\"$P\"}" "$BASE/bookmarks/$SYNC/handoffs"
chk "revoke one" "200" "$(code -H "Accept-Version: $V12" -X DELETE "$BASE/bookmarks/$SYNC/handoffs/$HID4")"
chk "revoked gone" "404" "$(code "${H[@]}" -X POST "$BASE/handoffs/$HID4/redeem")"
for i in 1 2 3 4 5; do curl -s -o /dev/null "${H[@]}" -d "{\"handoffId\":\"$(tok)\",\"payload\":\"$P\"}" "$BASE/bookmarks/$SYNC/handoffs"; done
chk "cap 406" "406" "$(code "${H[@]}" -d "{\"handoffId\":\"$(tok)\",\"payload\":\"$P\"}" "$BASE/bookmarks/$SYNC/handoffs")"
chk "revoke all" "5" "$(curl -s -H "Accept-Version: $V12" -X DELETE "$BASE/bookmarks/$SYNC/handoffs" | J "d['deleted']")"
HID5=$(tok)
curl -s -o /dev/null "${H[@]}" -d "{\"handoffId\":\"$HID5\",\"payload\":\"$P\"}" "$BASE/bookmarks/$SYNC/handoffs"
chk "delete sync" "200" "$(code -H "Accept-Version: $V12" -X DELETE "$BASE/bookmarks/$SYNC")"
chk "cascade 404" "404" "$(code "${H[@]}" -X POST "$BASE/handoffs/$HID5/redeem")"

echo "=== pass=$PASS fail=$FAIL ==="
[ "$FAIL" -eq 0 ]
