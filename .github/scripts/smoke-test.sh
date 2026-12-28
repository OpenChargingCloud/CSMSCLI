#!/bin/bash
#
# Startup smoke test for the CSMS on Linux/Debian CI legs.
#
# Starts the built CSMS in an isolated temporary directory and verifies:
#   1. GET /               returns 200 with the embedded web interface (<title>CSMS</title>)
#   2. GET /api/v1/status  returns 401 (JSON API locked without sign-in)
#   3. SSH port            greets with an SSH-2.0-* banner
#   4. "built from"        is present and (when REQUIRE_CLEAN_PROVENANCE=1) free of
#                          "unknown" or "-dirty" stamps.

set -u

dll="${1:-CSMSCLI/bin/Release/net11.0/cloud.charging.open.CSMS.dll}"
http_port="${HTTP_PORT:-18125}"
ssh_port="${SSH_PORT:-22125}"
require_clean="${REQUIRE_CLEAN_PROVENANCE:-1}"

tmp="$(mktemp -d)"
pid=""

cleanup() {
    if [ -n "$pid" ]; then
        kill "$pid" 2>/dev/null || true
        wait "$pid" 2>/dev/null || true
    fi
    rm -rf "$tmp"
}
trap cleanup EXIT

dotnet "$dll" \
    --port      "$http_port" \
    --ssh-port  "$ssh_port" \
    --accounts  "$tmp/accounts" \
    --config    "$tmp/configuration.json" \
    --no-log-file \
    > "$tmp/console.log" 2>&1 &
pid=$!

# curl -w writes "000" itself when it could not connect, so nothing
# may be appended on failure ("000000" is not "000"), and "|| true"
# keeps curl's exit 7 from ending the shell before it has waited.
root=000
for _ in $(seq 1 60); do
    root="$(curl -sS -o "$tmp/index.html" -w '%{http_code}' "http://127.0.0.1:${http_port}/" 2>/dev/null || true)"
    root="${root:-000}"
    if [ "$root" != 000 ]; then
        break
    fi
    # Gone rather than slow: stop waiting for it.
    kill -0 "$pid" 2>/dev/null || break
    sleep 1
done

api="$(curl -sS -o /dev/null -w '%{http_code}' "http://127.0.0.1:${http_port}/api/v1/status" 2>/dev/null || true)"
api="${api:-000}"

# The SSH server a node starts beside the web interface, on a port below 32768
# (out of Linux's ephemeral port range).
ssh_banner=""
for _ in $(seq 1 10); do
    ssh_banner="$(timeout 5 bash -c "exec 3<>/dev/tcp/127.0.0.1/${ssh_port} && head -n 1 <&3" 2>/dev/null | tr -d '\r' || true)"
    case "$ssh_banner" in
        SSH-2.0-*) break ;;
    esac
    kill -0 "$pid" 2>/dev/null || break
    sleep 1
done

# The banner comes last, after every server is up: a CSMS stopped as soon as
# they answered may not have said yet what it was built from. So it is waited
# for, up to the first entry below that one, which is when it is said in full.
for _ in $(seq 1 40); do
    awk '/^  built from/ { f = 1; next } f && /^  [^ ]/ { d = 1; exit } END { exit !d }' "$tmp/console.log" && break
    kill -0 "$pid" 2>/dev/null || break
    sleep 0.5
done

# Asked before it is stopped, so that the answer below means something.
running=0
kill -0 "$pid" 2>/dev/null && running=1

kill "$pid" 2>/dev/null || true
wait "$pid" 2>/dev/null || true
pid=""

echo "GET /                -> $root"
echo "GET /api/v1/status   -> $api"
echo "SSH ${ssh_port}            -> ${ssh_banner:-nothing}"

# What the banner says this was built from - in every run, not only a
# red one, because a stamp that reads "unknown" or "-dirty" is worth
# seeing while everything else is green.
provenance="$(awk '/^  built from/ { f = 1 } f && !/^  built from/ && !/^                 / { f = 0 } f' "$tmp/console.log" || true)"
if [ -n "$provenance" ]; then
    printf '%s\n' "$provenance"
fi

fault=0
if [ "$root" != 200 ]; then
    echo "The web interface did not answer."
    fault=1
elif ! grep -q "<title>CSMS</title>" "$tmp/index.html"; then
    echo "Something answered, but it is not the embedded web interface."
    fault=1
fi
if [ "$api" != 401 ]; then
    echo "The JSON API answered $api where 401 was expected: it is supposed to be shut to anyone not signed in."
    fault=1
fi
case "$ssh_banner" in
    SSH-2.0-*) ;;
    *) echo "The SSH server did not answer on ${ssh_port}."; fault=1 ;;
esac

if [ -z "$provenance" ]; then
    echo "The startup banner did not report any 'built from' provenance."
    fault=1
elif [ "$require_clean" = 1 ] && printf '%s\n' "$provenance" | grep -qE '(^|[[:space:]])unknown([[:space:]]|$)|-dirty'; then
    echo "Build provenance contains 'unknown' or '-dirty' in a clean CI build."
    fault=1
fi

if [ "$fault" != 0 ]; then
    echo
    if [ "$running" = 1 ]; then
        echo "It was still running when it was asked."
    else
        echo "It was no longer running when it was asked."
    fi
    echo "What it said, without first-start secrets:"
    grep -v -i -E 'password|private key' "$tmp/console.log" || echo "(nothing at all)"
    exit 1
fi
