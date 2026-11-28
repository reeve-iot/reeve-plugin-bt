#!/bin/sh
set -eu

DBUS_DIR=/run/reeve-dbus
DBUS_SOCKET="${DBUS_DIR}/system_bus_socket"
export DBUS_SYSTEM_BUS_ADDRESS="unix:path=${DBUS_SOCKET}"
ADAPTER="${Bluetooth__AdapterName:-auto}"

log() { echo "[reeve-bt-entrypoint] $*"; }

mkdir -p "$DBUS_DIR"

[ -f /etc/machine-id ] || dbus-uuidgen --ensure=/etc/machine-id 2>/dev/null || true
if [ ! -f /var/lib/dbus/machine-id ]; then
  mkdir -p /var/lib/dbus
  cp -f /etc/machine-id /var/lib/dbus/machine-id 2>/dev/null || true
fi

log "starting private system dbus-daemon on ${DBUS_SOCKET}"
dbus-daemon --config-file=/etc/reeve-dbus/system.conf --fork

i=0
while [ ! -S "$DBUS_SOCKET" ]; do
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
  log "starting bundled bluetoothd ($BLUETOOTHD) on the private bus; it is restarted whenever it exits"
  (
    delay=2
    while :; do
      started=$(date +%s)
      "$BLUETOOTHD" --experimental --nodetach || true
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
  ) &
else
  log "WARNING: bluetoothd was not found in the image — BLE discovery will not work"
fi

if command -v rfkill >/dev/null 2>&1; then
  rfkill unblock bluetooth 2>/dev/null || true
fi
if command -v hciconfig >/dev/null 2>&1; then
  case "$(printf '%s' "$ADAPTER" | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')" in
    auto | '') ADAPTER=auto ;;
  esac
  if [ "$ADAPTER" = auto ]; then
    for device in /sys/class/bluetooth/hci*; do
      [ -e "$device" ] || continue
      hciconfig "${device##*/}" up 2>/dev/null || true
    done
  else
    hciconfig "$ADAPTER" up 2>/dev/null || true
  fi
fi

log "launching adapter (DBUS_SYSTEM_BUS_ADDRESS=${DBUS_SYSTEM_BUS_ADDRESS}, adapter=${ADAPTER})"
exec dotnet Reeve.Adapters.Bluetooth.dll
