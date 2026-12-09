#!/usr/bin/env bash
# Prints an Entra access token for an app registration, with no client secret.
#
# Forgejo runner flow (the job needs `enable-openid-connect: true`), the same one
# tdpdf-fleet/scripts/Get-GraphToken.ps1 uses:
#   1. ask Forgejo for an OIDC token with audience `oidc-bridge`
#   2. POST it to the fleet's oidc-mint bridge, which returns an Entra client assertion
#   3. present that as a client assertion to login.microsoftonline.com
#
# Every Forgejo token is single-use at the bridge and the minted assertion lasts about five
# minutes, so this mints fresh ones on every call. Call it once per access token, right before
# you need it, never share the intermediate tokens.
#
#   build/ci/azure-oidc-token.sh <tenant-id> <client-id> <scope>
#   e.g. ... "$SIGN_TENANT_ID" "$SIGN_CLIENT_ID" https://codesigning.azure.net/.default
#
# stdout is the access token and nothing else; diagnostics go to stderr.
set -euo pipefail

tenant="${1:?tenant id}"
client="${2:?client id}"
scope="${3:?scope}"
bridge="${OIDC_BRIDGE_URL:-https://oidc-mint.cluster.thedoodleproject.net/token}"

if [ -z "${ACTIONS_ID_TOKEN_REQUEST_URL:-}" ] || [ -z "${ACTIONS_ID_TOKEN_REQUEST_TOKEN:-}" ]; then
  echo "error: no ACTIONS_ID_TOKEN_REQUEST_URL: the job needs 'enable-openid-connect: true'." >&2
  exit 1
fi

# Reads one JSON field from stdin; on failure prints the service's own error to stderr.
field() {
  python3 -c '
import json, sys
name, what = sys.argv[1], sys.argv[2]
raw = sys.stdin.read()
try:
    d = json.loads(raw)
except ValueError:
    sys.exit(f"error: {what} did not answer JSON: {raw[:300]!r}")
v = d.get(name)
if not v:
    why = d.get("error_description") or d.get("error") or raw[:300]
    sys.exit("error: %s gave no %s: %s" % (what, name, why))
print(v)
' "$1" "$2"
}

fj="$(curl -sS --max-time 60 -H "Authorization: Bearer ${ACTIONS_ID_TOKEN_REQUEST_TOKEN}" \
  "${ACTIONS_ID_TOKEN_REQUEST_URL}&audience=oidc-bridge" | field value "Forgejo OIDC")"

# The bridge answers {"error":"<reason>"} (sub_not_allowed, wrong_audience, replayed) on failure.
az="$(curl -sS --max-time 60 -X POST -H "Authorization: Bearer ${fj}" "$bridge" | field value "oidc-mint bridge")"

curl -sS --max-time 60 -X POST "https://login.microsoftonline.com/${tenant}/oauth2/v2.0/token" \
  --data-urlencode "client_id=${client}" \
  --data-urlencode "scope=${scope}" \
  --data-urlencode "grant_type=client_credentials" \
  --data-urlencode "client_assertion_type=urn:ietf:params:oauth:client-assertion-type:jwt-bearer" \
  --data-urlencode "client_assertion=${az}" | field access_token "Entra token endpoint"
