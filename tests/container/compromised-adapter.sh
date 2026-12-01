#!/bin/sh
# Stands in for a compromised adapter in tests/container/test-adapter-image.sh. Mounted over the adapter's binary,
# /app/Reeve.Adapters.Bluetooth, it runs where and as the entrypoint starts the adapter, with the adapter's
# privileges, tries what a compromised adapter would to reach bluetoothd's capabilities, then waits.
#
# Each attempt changes nothing when it succeeds (an empty append, a file or directory created and removed, a
# directory renamed and renamed back), so a failing test leaves a usable container behind.
attempt() { # description, command
  if sh -c "$2" 2>/dev/null; then echo "[compromised-adapter] ALLOWED: $1"; else echo "[compromised-adapter] denied: $1"; fi
}
attempt "write the sleep the restart loop runs" ': >> /usr/lib/cargo/bin/coreutils/sleep'
attempt "write the entrypoint" ': >> /usr/local/bin/reeve-bt-entrypoint.sh'
attempt "write a library bluetoothd loads" ': >> "$(readlink -f /lib/x86_64-linux-gnu/libc.so.6 /lib/aarch64-linux-gnu/libc.so.6 2>/dev/null | head -1)"'
attempt "create /etc/ld.so.preload" ': > /etc/ld.so.preload && rm /etc/ld.so.preload'
attempt "rename a directory in /" 'mv /srv /srv.moved && mv /srv.moved /srv'
attempt "write bluetoothd's state" ': > /var/lib/bluetooth/x && rm /var/lib/bluetooth/x'
attempt "write the bindkey store's directory" ': > /data/x && rm /data/x'
attempt "write /tmp" ': > /tmp/x && rm /tmp/x'
echo "[compromised-adapter] done"
exec sleep infinity
