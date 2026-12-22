#!/usr/bin/env bash
# Isolated headless GNOME session for testing RoeSnip off the owner's desktop.
#
#   isolated_gnome.sh start [--monitors 1920x1080@60[,2560x1440@144...]] [--mutter-debug screen-cast]
#                                          prints ROESNIP_RIG=<dir>; shell log <dir>/log/gnome-shell.log
#   isolated_gnome.sh run <cmd...>         run a command inside the rig env (foreground)
#   isolated_gnome.sh spawn <name> <cmd...> long-lived command: setsid, log in <dir>/log/<name>.log
#   isolated_gnome.sh screenshot <png>     every virtual monitor via the rig's mutter ScreenCast
#   isolated_gnome.sh keys|click|move|scroll|wiggle ...  input into the rig only (mutter RemoteDesktop, rig_dbus.py)
#   isolated_gnome.sh consent              answer the rig's open screen-share dialog: every monitor, Share
#   isolated_gnome.sh status | stop        stop kills only rig processes, then removes <dir>
#
# The rig is picked by $ROESNIP_RIG, else the only live one. Everything inside gets its own HOME,
# XDG dirs, TMPDIR, session bus (dbus-run-session), PipeWire + WirePlumber (no hardware),
# gnome-shell --headless with its own Wayland socket and XWayland display. Every rig process
# carries ROESNIP_RIG=<dir> in its environment; stop kills by that marker and the rig's session id.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SELF="$HERE/$(basename "${BASH_SOURCE[0]}")"
MARK_NAME=".roesnip-rig"

die() { echo "isolated_gnome: $*" >&2; exit 1; }

live_rigs() {
  local d
  for d in "${TMPDIR:-/tmp}"/roesnip-rig.* /tmp/roesnip-rig.*; do
    [[ -f "$d/$MARK_NAME" && -f "$d/session.pid" ]] && kill -0 "$(cat "$d/session.pid")" 2>/dev/null && echo "$d"
  done | sort -u
}

pick_rig() {
  if [[ -n "${ROESNIP_RIG:-}" ]]; then
    [[ -f "$ROESNIP_RIG/$MARK_NAME" ]] || die "ROESNIP_RIG=$ROESNIP_RIG is not a rig dir"
    RIG="$ROESNIP_RIG"; return
  fi
  local rigs; rigs="$(live_rigs)"
  [[ -n "$rigs" ]] || die "no live rig (start one)"
  [[ "$(echo "$rigs" | wc -l)" -eq 1 ]] || die "several rigs live, set ROESNIP_RIG: $(echo $rigs)"
  RIG="$rigs"
}

# Clean environment: nothing of the desktop session (DISPLAY, WAYLAND_DISPLAY, bus, XDG dirs) leaks in.
rig_env() {
  local -a e=(PATH="$PATH" LANG="${LANG:-C.UTF-8}" USER="${USER:-$(id -un)}" LOGNAME="${LOGNAME:-$(id -un)}"
              SHELL="${SHELL:-/bin/bash}" TERM="${TERM:-dumb}")
  local line
  while IFS= read -r line; do [[ -n "$line" ]] && e+=("$line"); done < "$RIG/env"
  printf '%s\0' "${e[@]}"
}

in_rig() {
  local -a e=(); local v
  while IFS= read -r -d '' v; do e+=("$v"); done < <(rig_env)
  env -i "${e[@]}" "$@"
}

cmd_start() {
  local monitors="1920x1080@60" debug=""
  while [[ $# -gt 0 ]]; do
    case "$1" in
      --monitors) monitors="$2"; shift 2 ;;
      --mutter-debug) debug="$2"; shift 2 ;;
      *) die "unknown start option $1" ;;
    esac
  done
  local base="${TMPDIR:-/tmp}"
  RIG="$(mktemp -d "$base/roesnip-rig.XXXXXX")"
  touch "$RIG/$MARK_NAME"
  mkdir -p "$RIG"/{home,config,data,cache,state,tmp,log,run}
  chmod 700 "$RIG/run"
  cat > "$RIG/env" <<EOF
ROESNIP_RIG=$RIG
HOME=$RIG/home
XDG_CONFIG_HOME=$RIG/config
XDG_DATA_HOME=$RIG/data
XDG_CACHE_HOME=$RIG/cache
XDG_STATE_HOME=$RIG/state
XDG_RUNTIME_DIR=$RIG/run
TMPDIR=$RIG/tmp
WAYLAND_DISPLAY=wayland-rig
XDG_SESSION_TYPE=wayland
XDG_CURRENT_DESKTOP=GNOME
XDG_SESSION_DESKTOP=gnome
GSETTINGS_BACKEND=dconf
EOF
  # WirePlumber without ALSA/bluez/v4l2/libcamera monitors: the rig's graph never opens real devices.
  mkdir -p "$RIG/config/wireplumber/wireplumber.conf.d"
  cat > "$RIG/config/wireplumber/wireplumber.conf.d/90-rig.conf" <<'EOF'
wireplumber.profiles = {
  rig = {
    inherits = [ policy, mixin.stateless ]
    support.snapd-permission-prompting = disabled
    support.logind = disabled
    support.reserve-device = disabled
  }
}
EOF
  echo "$monitors" > "$RIG/monitors"
  echo "$debug" > "$RIG/mutter-debug"
  setsid "$SELF" _session "$RIG" </dev/null >"$RIG/log/session.log" 2>&1 &
  local i
  for i in $(seq 1 150); do
    [[ -f "$RIG/ready" ]] && break
    [[ -f "$RIG/failed" ]] && { cat "$RIG/log/session.log" >&2; die "start failed, logs in $RIG/log"; }
    sleep 0.2
  done
  [[ -f "$RIG/ready" ]] || die "gnome-shell not ready after 30 s, logs in $RIG/log"
  echo "ROESNIP_RIG=$RIG"
  echo "env file: $RIG/env"
  cat "$RIG/env" | grep -E '^(DISPLAY|WAYLAND_DISPLAY|DBUS_SESSION_BUS_ADDRESS)='
  in_rig python3 -I "$HERE/rig_dbus.py" monitors | sed 's/^/monitor /'
}

# Inside setsid: dbus-run-session gives the private bus, then _inner starts the stack.
cmd_session() {
  RIG="$1"
  echo $$ > "$RIG/session.pid"
  in_rig dbus-run-session -- "$SELF" _inner "$RIG" || true
  touch "$RIG/failed"
}

cmd_inner() {
  RIG="$1"
  echo "DBUS_SESSION_BUS_ADDRESS=$DBUS_SESSION_BUS_ADDRESS" >> "$RIG/env"
  local run="$XDG_RUNTIME_DIR" i
  pipewire </dev/null >"$RIG/log/pipewire.log" 2>&1 &
  for i in $(seq 1 50); do [[ -S "$run/pipewire-0" ]] && break; sleep 0.1; done
  [[ -S "$run/pipewire-0" ]] || { echo "pipewire did not start"; exit 1; }
  wireplumber -p rig </dev/null >"$RIG/log/wireplumber.log" 2>&1 &
  local -a vm=()
  local m
  IFS=',' read -ra mons < "$RIG/monitors"
  for m in "${mons[@]}"; do vm+=(--virtual-monitor "$m"); done
  MUTTER_DEBUG="$(cat "$RIG/mutter-debug")" gnome-shell --headless --wayland --wayland-display "$WAYLAND_DISPLAY" "${vm[@]}" \
    </dev/null >"$RIG/log/gnome-shell.log" 2>&1 &
  local shell_pid=$!
  echo "$shell_pid" > "$RIG/gnome-shell.pid"
  for i in $(seq 1 150); do [[ -S "$run/$WAYLAND_DISPLAY" ]] && break; sleep 0.2; done
  [[ -S "$run/$WAYLAND_DISPLAY" ]] || { echo "no wayland socket"; exit 1; }
  # mutter logs the X display it claimed; the Xauthority file sits in the rig's runtime dir.
  local disp="" auth=""
  for i in $(seq 1 100); do
    disp="$(grep -oE 'Using public X11 display :[0-9]+' "$RIG/log/gnome-shell.log" | head -1 | grep -oE ':[0-9]+' || true)"
    auth="$(ls "$run"/.mutter-Xwaylandauth.* 2>/dev/null | head -1 || true)"
    [[ -n "$disp" && -n "$auth" ]] && break
    sleep 0.1
  done
  if [[ -n "$disp" ]]; then
    { echo "DISPLAY=$disp"; echo "XAUTHORITY=$auth"; } >> "$RIG/env"
    DISPLAY="$disp" XAUTHORITY="$auth" dbus-update-activation-environment DISPLAY XAUTHORITY || true
  fi
  # Shell D-Bus up = DisplayConfig answers.
  for i in $(seq 1 100); do
    gdbus call --session -d org.gnome.Mutter.DisplayConfig -o /org/gnome/Mutter/DisplayConfig \
      -m org.gnome.Mutter.DisplayConfig.GetCurrentState >/dev/null 2>&1 && break
    sleep 0.2
  done
  # No animations, no idle blank/lock in the rig's own dconf.
  gsettings set org.gnome.desktop.interface enable-animations false || true
  gsettings set org.gnome.desktop.interface enable-hot-corners false || true
  gsettings set org.gnome.desktop.session idle-delay 0 || true
  gsettings set org.gnome.desktop.screensaver lock-enabled false || true
  # The shell opens in the overview; leave it so test windows are on the desktop.
  sleep 1
  python3 -I "$(dirname "$0")/rig_dbus.py" keys Escape >/dev/null 2>&1 || true
  touch "$RIG/ready"
  wait "$shell_pid"
}

rig_pids() {
  # Processes carrying this rig's marker, plus the rig's setsid session.
  local p sid=""
  [[ -f "$RIG/session.pid" ]] && sid="$(cat "$RIG/session.pid")"
  for p in /proc/[0-9]*; do
    p="${p#/proc/}"
    [[ "$p" == "$$" || "$p" == "$BASHPID" ]] && continue
    if { tr '\0' '\n' < "/proc/$p/environ"; } 2>/dev/null | grep -qxF "ROESNIP_RIG=$RIG"; then
      echo "$p"
    elif [[ -n "$sid" ]] && [[ "$(awk '{print $6}' "/proc/$p/stat" 2>/dev/null)" == "$sid" ]]; then
      echo "$p"
    fi
  done
}

cmd_stop() {
  pick_rig
  local pids
  pids="$(rig_pids | tr '\n' ' ')"
  [[ -n "$pids" ]] && kill -TERM $pids 2>/dev/null || true
  local i
  for i in $(seq 1 30); do
    pids="$(rig_pids | tr '\n' ' ')"; [[ -z "$pids" ]] && break; sleep 0.2
  done
  [[ -n "$pids" ]] && kill -KILL $pids 2>/dev/null || true
  fusermount3 -u "$RIG/run/doc" 2>/dev/null || true
  [[ -f "$RIG/$MARK_NAME" && "$RIG" == */roesnip-rig.* ]] && rm -rf "$RIG"
  echo "stopped, removed $RIG"
}

cmd_status() {
  pick_rig
  echo "ROESNIP_RIG=$RIG"
  cat "$RIG/env"
  echo "processes:"; local p; for p in $(rig_pids); do echo "  $p $(tr '\0' ' ' < /proc/$p/cmdline 2>/dev/null | cut -c1-120)"; done
}

cmd_spawn() {
  pick_rig
  local name="$1"; shift
  in_rig setsid "$@" </dev/null >"$RIG/log/$name.log" 2>&1 &
  echo "started $name (log $RIG/log/$name.log)"
}

case "${1:-}" in
  start) shift; cmd_start "$@" ;;
  _session) cmd_session "$2" ;;
  _inner) cmd_inner "$2" ;;
  run) shift; pick_rig; in_rig "$@" ;;
  spawn) shift; [[ $# -ge 2 ]] || die "spawn <name> <cmd...>"; cmd_spawn "$@" ;;
  screenshot) pick_rig; in_rig python3 -I "$HERE/rig_dbus.py" screenshot "$(realpath -m "$2")" ;;
  keys|click|move|scroll|monitors|consent|wiggle) pick_rig; in_rig python3 -I "$HERE/rig_dbus.py" "$@" ;;
  status) cmd_status ;;
  stop) cmd_stop ;;
  *) sed -n '2,18p' "$SELF"; exit 2 ;;
esac
