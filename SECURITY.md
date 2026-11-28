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
- The adapter runs as root with host networking and `NET_ADMIN`, `NET_RAW` and `NET_BIND_SERVICE`, because it
  drives the radio directly. Run it only on nodes where that is acceptable.
- Bindkeys are stored encrypted by Reeve and by the adapter, travel to the adapter only sealed to its public key,
  and are never logged. The adapter's master key sits beside its store on the bindkey volume, so protect that
  volume like the keys themselves.
- The adapter's D-Bus bus is private to its container; its only other peer is the bundled `bluetoothd`.
