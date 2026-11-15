#!/usr/bin/env bash
# Checks an OpenSSH allowed-signers file for the SIAARA release signature (R-239):
#
#     bash tools/release/check_signers.sh <release-signers file> <expected key fingerprint>
#
# The file must hold exactly one signer line (comments and blank lines aside), for the principal
# release@siaara, limited to the namespace siaara-release, and the key's fingerprint
# (ssh-keygen -lf, SHA256:...) must equal the expected one, which the workflows pin. Prints the
# fingerprint; exit 1 on any mismatch.
set -euo pipefail

[ $# -eq 2 ] || { echo "usage: $0 <release-signers file> <SHA256:fingerprint>" >&2; exit 2; }
file=$1 want=$2

lines=$(grep -Ev '^[[:space:]]*(#|$)' "$file" || true)
count=$(printf '%s' "$lines" | grep -c '' || true)
if [ "$count" != "1" ]; then
  echo "::error::$file must hold exactly one signer line, found $count"
  exit 1
fi
line=$(printf '%s' "$lines" | tr -d '\r')
re='^release@siaara namespaces="siaara-release" (ssh-[a-z0-9-]+|ecdsa-sha2-[a-z0-9-]+) [A-Za-z0-9+/=]+( .*)?$'
if ! printf '%s\n' "$line" | grep -Eq "$re"; then
  echo "::error::$file: the line is not 'release@siaara namespaces=\"siaara-release\" <key type> <key> [comment]'"
  exit 1
fi
key=$(mktemp)
trap 'rm -f "$key"' EXIT
printf '%s\n' "$line" | sed -E 's/^release@siaara namespaces="siaara-release" //' > "$key"
got=$(ssh-keygen -lf "$key" | awk '{print $2}')
if [ "$got" != "$want" ]; then
  echo "::error::$file holds the key $got, not the pinned release key $want"
  exit 1
fi
echo "release signer key $got (pinned)"
