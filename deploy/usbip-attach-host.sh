#!/usr/bin/env bash
set -euo pipefail

REMOTE="${1:-}"
BUSID="${2:-}"

if [[ -z "$REMOTE" || -z "$BUSID" ]]; then
  echo "usage: sudo $0 <exporter-host> <busid>   (e.g. sudo $0 192.0.2.10 1-1.4)" >&2
  exit 2
fi

if [[ "$(id -u)" -ne 0 ]]; then
  echo "error: must run as root (loads vhci-hcd and attaches over USB/IP)." >&2
  exit 1
fi

for tool in usbip hciconfig modprobe; do
  command -v "$tool" >/dev/null 2>&1 || {
    echo "error: '$tool' not found. Install: 'usbip' (linux-tools) and 'bluez'." >&2
    exit 1
  }
done

echo "[usbip] loading vhci-hcd ..."
modprobe vhci-hcd

before="$(ls /sys/class/bluetooth 2>/dev/null | sort || true)"

echo "[usbip] attaching ${REMOTE} busid ${BUSID} ..."
usbip attach -r "$REMOTE" -b "$BUSID"

echo "[usbip] waiting for the new hci interface ..."
new_hci=""
for _ in $(seq 1 50); do
  after="$(ls /sys/class/bluetooth 2>/dev/null | sort || true)"
  new_hci="$(comm -13 <(printf '%s\n' "$before") <(printf '%s\n' "$after") | head -n1 || true)"
  [[ -n "$new_hci" ]] && break
  sleep 0.2
done

if [[ -z "$new_hci" ]]; then
  echo "[usbip] attached, but no NEW hci interface appeared yet. Check 'hciconfig -a' / 'dmesg'." >&2
  exit 1
fi

hciconfig "$new_hci" up 2>/dev/null || true
echo "[usbip] OK — remote dongle is now local '${new_hci}'."
echo "[usbip] set the workload's Adapter (Bluetooth__AdapterName) to: ${new_hci}"
