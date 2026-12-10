#!/bin/sh
# Entrypoint of the Bluetooth LE adapter image. See docs/architecture/README.md#privileges.
#
# REEVE_BT_BLUEZ_SOURCE=bundled (default; the plugin manifest reeve-plugin.json). The container starts as root,
# because a private dbus-daemon and bluetoothd run in it. Reeve starts it with every capability dropped except
# NET_ADMIN, NET_RAW and NET_BIND_SERVICE, and with no_new_privs set. The entrypoint narrows that per process:
#     bluetoothd (and its restart loop)  NET_ADMIN, NET_RAW, NET_BIND_SERVICE
#     dbus-daemon (private bus)          no capabilities
#     .NET adapter (PID 1)               no capabilities
# They all keep uid 0: changing user needs SETUID and SETGID, which a Reeve workload manifest cannot declare.
# With no_new_privs set, a process whose permitted set was emptied cannot get a capability back, not even by
# executing another program as root. The entrypoint sets no_new_privs itself as well, in case a runtime did not.
# Sharing uid 0 and a writable root filesystem with bluetoothd, the adapter could still replace a program that
# bluetoothd's restart loop runs; so where the kernel offers Landlock, the adapter and dbus-daemon may read and
# execute anywhere but write only below the directories they need (the bindkey store, /tmp, the bus's socket).
#
# REEVE_BT_BLUEZ_SOURCE=host (the plugin manifest reeve-plugin.host.json). The adapter uses the host's
# bluetoothd over the host's system bus, mounted read-only at REEVE_BT_HOST_DBUS_DIR (by default /var/run/dbus,
# which is /run/dbus in the image). Neither dbus-daemon nor bluetoothd starts, and the
# container runs as uid 65532 with no capabilities. It refuses to run as root: uid 0 on the host's system bus is
# root on the host.
set -eu

ADAPTER_UID=65532
# NET_ADMIN: the kernel's Bluetooth management socket. NET_BIND_SERVICE: the L2CAP PSMs below 0x1001 that
# bluetoothd listens on (SDP on PSM 1, ATT over BR/EDR on PSM 31); without it, bluetoothd cannot create the GATT
# database of a dual-mode controller and does not register it. NET_RAW: raw HCI access.
BLUEZ_CAPS=cap_net_admin,cap_net_raw,cap_net_bind_service
ADAPTER_CAPS=

PRIVATE_DBUS_CONFIG=/etc/reeve-dbus/system.conf
PRIVATE_DBUS_DIR=/run/reeve-dbus
PRIVATE_DBUS_SOCKET="${PRIVATE_DBUS_DIR}/system_bus_socket"
SELF=/usr/local/bin/reeve-bt-entrypoint.sh

log() { echo "[reeve-bt-entrypoint] $*"; }
fail() {
  echo "[reeve-bt-entrypoint] ERROR: $*" >&2
  exit 78
}

# Landlock. The filesystem rights it handles grow with the kernel: refer since Linux 5.19 (ABI 2), truncate since
# 6.2 (ABI 3). probe_landlock picks the widest set the kernel takes, or turns Landlock off.
LANDLOCK_BASE=execute,write-file,read-file,read-dir,remove-dir,remove-file,make-char,make-dir,make-reg,make-sock,make-fifo,make-block,make-sym
LANDLOCK_HANDLED=
LANDLOCK=off

# Prints the setpriv options that let a process read and execute anywhere but write only below the given
# directories and to /dev/null, or nothing while Landlock is off. Below those directories it may also create,
# remove and rename files (but no device nodes). The paths hold no blanks, so the caller may split the output.
landlock_opts() {
  [ "$LANDLOCK" = on ] || return 0
  rw=$(printf ',%s,' "$LANDLOCK_HANDLED" | sed -e 's/,execute,/,/; s/,make-char,/,/; s/,make-block,/,/; s/^,//; s/,$//')
  printf '%s' "--landlock-access fs:${LANDLOCK_HANDLED} --landlock-rule path-beneath:read-file,read-dir,execute:/"
  printf ' %s' "--landlock-rule path-beneath:read-file,write-file:/dev/null"
  for path in "$@"; do
    printf ' %s' "--landlock-rule path-beneath:${rw}:${path}"
  done
}

# Turns Landlock on with the widest set of rights the kernel takes, or leaves it off, with a warning, where the
# kernel (or the runtime's seccomp profile) offers none.
probe_landlock() {
  for handled in "${LANDLOCK_BASE},refer,truncate" "${LANDLOCK_BASE},refer" "$LANDLOCK_BASE"; do
    LANDLOCK_HANDLED=$handled
    LANDLOCK=on
    # shellcheck disable=SC2046 # landlock_opts prints blank-separated options
    if setpriv $(landlock_opts /tmp) -- true 2>/dev/null; then
      return 0
    fi
  done
  LANDLOCK=off
  log "WARNING: the kernel offers no Landlock here, so the adapter and dbus-daemon may write wherever uid ${START_UID} may (with the bundled BlueZ, a compromised adapter could then reach bluetoothd's capabilities)"
}

# Runs a command with exactly the given capabilities (a comma-separated list, or empty for none) as permitted and
# effective set, and no inheritable or ambient ones, under no_new_privs. The second argument lists the
# directories, blank-separated, below which it may write (Landlock), or is '-' to leave it unconfined.
with_caps() {
  caps=$1
  writable=$2
  shift 2
  # shellcheck disable=SC2046,SC2086 # landlock_opts prints blank-separated options; $writable is a list
  setpriv --no-new-privs $([ "$writable" = - ] || landlock_opts $writable) --inh-caps=-all --ambient-caps=-all -- \
    capsh --caps="${caps:+${caps}=ep}" --shell=/bin/sh -- -c 'exec "$0" "$@"' "$@"
}

# with_caps in place of the entrypoint itself.
exec_with_caps() {
  caps=$1
  writable=$2
  shift 2
  # shellcheck disable=SC2046,SC2086 # as in with_caps
  exec setpriv --no-new-privs $([ "$writable" = - ] || landlock_opts $writable) --inh-caps=-all --ambient-caps=-all -- \
    capsh --caps="${caps:+${caps}=ep}" --shell=/bin/sh -- -c 'exec "$0" "$@"' "$@"
}

# Keeps bluetoothd running: it is restarted whenever it exits, after a delay that starts at two seconds, doubles up
# to a minute and starts over once bluetoothd has stayed up for a minute. Runs with BLUEZ_CAPS (with_caps).
supervise_bluetoothd() {
  bluetoothd=$1
  delay=2
  while :; do
    started=$(date +%s)
    "$bluetoothd" --nodetach || true
    if [ $(( $(date +%s) - started )) -ge 60 ]; then
      delay=2
    fi
    log "bluetoothd exited; restarting it in ${delay}s"
    sleep "$delay"
    delay=$(( delay * 2 ))
    if [ "$delay" -gt 60 ]; then
      delay=60
    fi
  done
}

if [ "${1:-}" = "--supervise-bluetoothd" ]; then
  supervise_bluetoothd "$2"
  exit 0
fi

ADAPTER="${Bluetooth__AdapterName:-auto}"
SOURCE=$(printf '%s' "${REEVE_BT_BLUEZ_SOURCE:-bundled}" | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')
[ -n "$SOURCE" ] || SOURCE=bundled
START_UID=$(id -u)

# The adapter writes its bindkey store and master key, and .NET writes below /tmp. The store's directory is created
# here, because under Landlock the adapter may not create it. Only an absolute store path below / is writable;
# the manifests set /data/bindkeys.dat through Bluetooth__BindkeyStorePath, the setting the entrypoint reads.
STORE_PATH="${Bluetooth__BindkeyStorePath:-/var/lib/reeve-bluetooth/bindkeys.dat}"
ADAPTER_WRITES="/tmp"
case "$STORE_PATH" in
  /?*/*)
    STORE_DIR="${STORE_PATH%/*}"
    mkdir -p "$STORE_DIR" 2>/dev/null || true
    if [ -d "$STORE_DIR" ]; then
      ADAPTER_WRITES="$ADAPTER_WRITES $STORE_DIR"
    fi
    ;;
  *) log "WARNING: the bindkey store path '${STORE_PATH}' is not an absolute path below /; under Landlock the adapter cannot write it" ;;
esac
case "$ADAPTER_WRITES" in
  *[[:space:]]*[[:space:]]*) fail "the bindkey store path '${STORE_PATH}' must not contain blanks" ;;
  *) ;;
esac

case "$SOURCE" in
  host)
    HOST_DBUS_DIR="${REEVE_BT_HOST_DBUS_DIR:-/var/run/dbus}"
    HOST_DBUS_SOCKET="${HOST_DBUS_DIR%/}/system_bus_socket"
    if [ "$START_UID" -eq 0 ]; then
      fail "REEVE_BT_BLUEZ_SOURCE is 'host', but the container runs as root. uid 0 on the host's system bus is root on the host, so the adapter refuses to start. Install the host variant of the plugin (reeve-plugin.host.json), which runs the container as uid ${ADAPTER_UID}."
    fi
    if [ ! -S "$HOST_DBUS_SOCKET" ]; then
      fail "REEVE_BT_BLUEZ_SOURCE is 'host', but there is no D-Bus socket at ${HOST_DBUS_SOCKET}. Mount the host directory that holds the system bus socket (the dbusHostPath parameter, usually /var/run/dbus) and make sure the host runs dbus-daemon and bluetoothd."
    fi
    if [ "$START_UID" -ne "$ADAPTER_UID" ]; then
      log "WARNING: running as uid ${START_UID}; the host's D-Bus policy must let this uid talk to org.bluez"
    fi
    export DBUS_SYSTEM_BUS_ADDRESS="unix:path=${HOST_DBUS_SOCKET}"
    log "using the host's bluetoothd over ${HOST_DBUS_SOCKET}; starting neither dbus-daemon nor bluetoothd"
    probe_landlock
    log "launching adapter as uid ${START_UID} (adapter=${ADAPTER}, writes only below: ${ADAPTER_WRITES}, Landlock ${LANDLOCK})"
    # shellcheck disable=SC2046,SC2086 # as in with_caps
    exec setpriv --no-new-privs $(landlock_opts $ADAPTER_WRITES) -- /app/Reeve.Adapters.Bluetooth
    ;;
  bundled) ;;
  *) fail "unknown REEVE_BT_BLUEZ_SOURCE '${REEVE_BT_BLUEZ_SOURCE}'; expected 'bundled' or 'host'" ;;
esac

if [ "$START_UID" -ne 0 ]; then
  fail "the bundled BlueZ stack (a private dbus-daemon and bluetoothd) needs the container to start as root (privileges.runAsRoot), but it runs as uid ${START_UID}. Start it as root (docker run --user 0), or use the host variant of the plugin (reeve-plugin.host.json) to use the host's bluetoothd."
fi
for socket in /run/dbus/system_bus_socket /var/run/dbus/system_bus_socket; do
  if [ -e "$socket" ]; then
    fail "a D-Bus socket is mounted at ${socket}. Its processes run as uid 0, and uid 0 on the host's system bus is root on the host, so the bundled stack refuses to start next to it. Remove the mount, or use the host variant of the plugin (reeve-plugin.host.json)."
  fi
done
for tool in setpriv capsh; do
  command -v "$tool" >/dev/null 2>&1 || fail "$tool is missing from the image, so the entrypoint cannot drop capabilities"
done

export DBUS_SYSTEM_BUS_ADDRESS="unix:path=${PRIVATE_DBUS_SOCKET}"
probe_landlock

# Docker keeps /run across a restart of the container: start the bus's directory afresh.
rm -rf "$PRIVATE_DBUS_DIR"
mkdir -m 0755 "$PRIVATE_DBUS_DIR"

log "starting private system dbus-daemon on ${PRIVATE_DBUS_SOCKET} without capabilities (writes only below ${PRIVATE_DBUS_DIR}, Landlock ${LANDLOCK})"
with_caps "$ADAPTER_CAPS" "$PRIVATE_DBUS_DIR" dbus-daemon --config-file="$PRIVATE_DBUS_CONFIG" --fork

i=0
while [ ! -S "$PRIVATE_DBUS_SOCKET" ]; do
  i=$((i + 1))
  if [ "$i" -ge 50 ]; then
    log "WARNING: private dbus socket did not appear after 5s"
    break
  fi
  sleep 0.1
done

BLUETOOTHD=""
for candidate in /usr/libexec/bluetooth/bluetoothd /usr/lib/bluetooth/bluetoothd /usr/sbin/bluetoothd; do
  if [ -x "$candidate" ]; then
    BLUETOOTHD="$candidate"
    break
  fi
done

if [ -n "$BLUETOOTHD" ]; then
  log "starting bundled bluetoothd ($BLUETOOTHD) on the private bus with ${BLUEZ_CAPS}; it is restarted whenever it exits"
  (exec_with_caps "$BLUEZ_CAPS" - "$SELF" --supervise-bluetoothd "$BLUETOOTHD") &
else
  log "WARNING: bluetoothd was not found in the image — BLE discovery will not work"
fi

if command -v rfkill >/dev/null 2>&1; then
  with_caps "$ADAPTER_CAPS" - rfkill unblock bluetooth 2>/dev/null || true
fi
if command -v hciconfig >/dev/null 2>&1; then
  case "$(printf '%s' "$ADAPTER" | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')" in
    auto | '') ADAPTER=auto ;;
    *) ;;
  esac
  if [ "$ADAPTER" = auto ]; then
    for device in /sys/class/bluetooth/hci*; do
      [ -e "$device" ] || continue
      with_caps "$BLUEZ_CAPS" - hciconfig "${device##*/}" up 2>/dev/null || true
    done
  else
    with_caps "$BLUEZ_CAPS" - hciconfig "$ADAPTER" up 2>/dev/null || true
  fi
fi

log "launching adapter without capabilities (DBUS_SYSTEM_BUS_ADDRESS=${DBUS_SYSTEM_BUS_ADDRESS}, adapter=${ADAPTER}, writes only below: ${ADAPTER_WRITES}, Landlock ${LANDLOCK})"
# with_caps only execs (setpriv, capsh, sh, the adapter), so the adapter becomes PID 1.
exec_with_caps "$ADAPTER_CAPS" "$ADAPTER_WRITES" /app/Reeve.Adapters.Bluetooth
