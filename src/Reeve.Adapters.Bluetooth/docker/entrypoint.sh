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

# Runs a command with exactly the given capabilities (a comma-separated list, or empty for none) as permitted and
# effective set, and no inheritable or ambient ones, under no_new_privs.
with_caps() {
  caps=$1
  shift
  setpriv --no-new-privs --inh-caps=-all --ambient-caps=-all -- \
    capsh --caps="${caps:+${caps}=ep}" --shell=/bin/sh -- -c 'exec "$0" "$@"' "$@"
}

# with_caps in place of the entrypoint itself.
exec_with_caps() {
  caps=$1
  shift
  exec setpriv --no-new-privs --inh-caps=-all --ambient-caps=-all -- \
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
    log "launching adapter as uid ${START_UID} (adapter=${ADAPTER})"
    exec setpriv --no-new-privs -- dotnet Reeve.Adapters.Bluetooth.dll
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

mkdir -p "$PRIVATE_DBUS_DIR"
[ -f /etc/machine-id ] || dbus-uuidgen --ensure=/etc/machine-id 2>/dev/null || true
if [ ! -f /var/lib/dbus/machine-id ]; then
  mkdir -p /var/lib/dbus
  cp -f /etc/machine-id /var/lib/dbus/machine-id 2>/dev/null || true
fi

log "starting private system dbus-daemon on ${PRIVATE_DBUS_SOCKET} without capabilities"
with_caps "$ADAPTER_CAPS" dbus-daemon --config-file="$PRIVATE_DBUS_CONFIG" --fork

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
  (exec_with_caps "$BLUEZ_CAPS" "$SELF" --supervise-bluetoothd "$BLUETOOTHD") &
else
  log "WARNING: bluetoothd was not found in the image — BLE discovery will not work"
fi

if command -v rfkill >/dev/null 2>&1; then
  with_caps "$ADAPTER_CAPS" rfkill unblock bluetooth 2>/dev/null || true
fi
if command -v hciconfig >/dev/null 2>&1; then
  case "$(printf '%s' "$ADAPTER" | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')" in
    auto | '') ADAPTER=auto ;;
  esac
  if [ "$ADAPTER" = auto ]; then
    for device in /sys/class/bluetooth/hci*; do
      [ -e "$device" ] || continue
      with_caps "$BLUEZ_CAPS" hciconfig "${device##*/}" up 2>/dev/null || true
    done
  else
    with_caps "$BLUEZ_CAPS" hciconfig "$ADAPTER" up 2>/dev/null || true
  fi
fi

log "launching adapter without capabilities (DBUS_SYSTEM_BUS_ADDRESS=${DBUS_SYSTEM_BUS_ADDRESS}, adapter=${ADAPTER})"
# with_caps only execs (setpriv, capsh, sh, dotnet), so the adapter becomes PID 1.
exec_with_caps "$ADAPTER_CAPS" dotnet Reeve.Adapters.Bluetooth.dll
