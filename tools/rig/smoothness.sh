#!/usr/bin/env bash
# smoothness.sh <RoeSnip binary> <hz> <mp4|gif>:<fps>[:<recopts json>]...
# How evenly a recording moves: starts a rig whose monitor runs at <hz> with tick_anim.py on it, makes
# one 4 s take per spec and prints motion_steps.py for each plus the recorder's own log lines.
#   smoothness.sh out/RoeSnip 144 mp4:60 'mp4:60:{"smoothMotion":false}' gif:50
# BUSY=1 plays a noise picture instead and records the whole MONITOR (default 1920x1080): does everything keep up?
# KEEP=<dir> keeps the takes, SECONDS_PER_TAKE overrides the 4 s. Rigs at different rates can run side by side.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
RIG="$HERE/isolated_gnome.sh"
BIN="$(realpath "$1")"; HZ="$2"; shift 2
OUT="${KEEP:-$(mktemp -d)}"; mkdir -p "$OUT"
ROESNIP_RIG="$("$RIG" start --monitors "${MONITOR:=1920x1080}@$HZ" | sed -n 's/^ROESNIP_RIG=//p' | head -1)"
export ROESNIP_RIG
trap '"$RIG" stop >/dev/null 2>&1 || true; [[ -n "${KEEP:-}" ]] || rm -rf "$OUT"' EXIT

auto() { "$RIG" run "$BIN" --auto "$1" | tail -1; }
want() { # waits for a session mode
  local i
  for i in $(seq 1 60); do [[ "$(auto state)" == *"\"mode\":\"$1\""* ]] && return; sleep 0.2; done
  echo "stuck waiting for $1" >&2; exit 1
}

"$RIG" spawn anim python3 "$HERE/tick_anim.py" ${BUSY:+--busy} >/dev/null
"$RIG" spawn roesnip "$BIN" --automation >/dev/null
sleep 3
auto trigger >/dev/null; sleep 2; "$RIG" consent >/dev/null; sleep 2
auto '{"cmd":"key","key":"Escape"}' >/dev/null

for spec in "$@"; do
  IFS=: read -r fmt fps opts <<< "$spec"
  want idle; auto trigger >/dev/null; want overlay
  # Narrower than the monitor: RoeSnip's own panel is recorded on Linux and must stay outside.
  region='"x":0,"y":100,"w":1240,"h":720'
  [[ -z "${BUSY:-}" ]] || region="\"x\":0,\"y\":0,\"w\":${MONITOR%x*},\"h\":${MONITOR#*x}"
  auto "{\"cmd\":\"select\",$region}" >/dev/null
  auto "{\"cmd\":\"record\",\"format\":\"$fmt\"}" >/dev/null; want setup
  auto '{"cmd":"recopts","smoothMotion":true,"rateControl":"Auto"}' >/dev/null
  if [[ -n "$opts" ]]; then auto "${opts/\{/\{\"cmd\":\"recopts\",}" >/dev/null; fi
  auto "{\"cmd\":\"fps\",\"value\":$fps}" | grep '"ok":false' || true
  file="$OUT/$HZ-$fps-$(date +%s%N).$fmt"
  auto '{"cmd":"chrome","action":"start"}' >/dev/null; sleep "${SECONDS_PER_TAKE:-4}"
  auto '{"cmd":"chrome","action":"stop"}' >/dev/null; want reviewing
  auto "{\"cmd\":\"chrome\",\"action\":\"save\",\"path\":\"$file\"}" >/dev/null; sleep 1
  auto '{"cmd":"chrome","action":"cancel"}' >/dev/null
  echo "== $HZ Hz -> $spec ($(stat -c %s "$file") bytes)"
  [[ -n "${BUSY:-}" ]] || python3 "$HERE/motion_steps.py" "$file" 1240 720
done
grep -hE "motion blend|recording pacing|pump:" "$ROESNIP_RIG/config/roesnip-app/roesnip.log" | cut -c 28-
