# Security policy

## Reporting a vulnerability

Report privately through GitHub private vulnerability reporting: use **Report a vulnerability** on this
repository's **Security** tab, or open [a new advisory](https://github.com/reeve-iot/reeve-plugin-bt/security/advisories/new).
Do not open a public issue or pull request for a vulnerability.

Include the affected version, how to reproduce the problem, and what an attacker gains. We discuss the fix in the
advisory and publish it once a fixed release is out.

A vulnerability in Reeve itself belongs to [`reeve-iot/reeve`](https://github.com/reeve-iot/reeve/security).

## Supported versions

Security fixes go into the newest release. Upgrade to it before reporting a problem found on an older one.

## What the integration trusts

- The plugin runs inside the Reeve backend with the trust of any native plugin.
- With the bundled BlueZ (`reeve-plugin.json`), the adapter's container starts as root with host networking and
  `NET_ADMIN`, `NET_RAW` and `NET_BIND_SERVICE`, because its `bluetoothd` drives the radio directly. Only
  `bluetoothd` keeps those capabilities; `dbus-daemon` and the adapter run with none, under `no_new_privs`, but
  all three keep uid 0, because a Reeve workload cannot change user. Where the kernel offers Landlock, the adapter
  and `dbus-daemon` may write only below their own directories, so a compromised adapter cannot replace what
  `bluetoothd` runs; without Landlock it could, and so reach `bluetoothd`'s capabilities. Run it only on nodes
  where that is acceptable.
- With the host's BlueZ (`reeve-plugin.host.json`), the adapter runs as uid 65532 with no capabilities and no host
  networking, and reaches the host's `bluetoothd` over the host's system bus. The host D-Bus policy file
  (`deploy/host-bluez/reeve-bluetooth.conf`) denies it everything on `org.bluez` but the calls scanning needs, so
  it cannot pair, connect, remove devices, change properties or register agents. It refuses to run as root, because
  uid 0 on the host's bus is root on the host; the bundled variant refuses to start next to a host bus for the
  same reason.
- Bindkeys are stored encrypted by Reeve and by the adapter, travel to the adapter only sealed to its public key,
  and are never logged. The adapter's master key sits beside its store on the bindkey volume, so protect that
  volume like the keys themselves.
- The bundled variant's D-Bus bus is private to its container; its only other peer is the bundled `bluetoothd`.
  It admits uid 0 only and lets no one own a name other than `org.bluez`.
