# Changelog

All notable changes to this project are recorded here, following
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The plugin and the adapter image are released together
under one `vX.Y.Z` tag.

## [1.7.0] - 2026-12-27

### Added

- SwitchBot sensors are decoded and appear as devices: the meters (Meter, Meter Plus, Indoor/Outdoor
  Thermo-Hygrometer, Meter Pro, Meter Pro CO2), the Hub 2's temperature, humidity and illuminance, and the motion,
  contact and water leak sensors. They need no key. SwitchBot devices that are operated over a connection are not
  reported.
- Sensors can report carbon dioxide, motion, contact, leak, tamper and battery low.
- iBeacon tags with a public or static address appear as sensors that report presence, with the proximity UUID,
  major, minor, measured power and an estimated distance as vendor properties. A tag that has gone silent reports
  that it is not present.

### Changed

- Built on Reeve SDK 1.16.0 and packed with Reeve.PluginDev 1.16.0. The plugins need a Reeve host with SDK 1.16.0
  support.
- When the adapter tracks its limit of 512 devices and all of them are still being heard, it ignores every other
  device and logs a warning, instead of dropping a tracked device.

### Fixed

- A device that fell silent around a restart of the adapter no longer stays online in Reeve for ever. The adapter
  saves the list of announced devices beside the bindkeys and reports the ones it does not hear again. Devices
  announced by an earlier version are covered once this version has heard them.
- A device is no longer forgotten before Reeve was told that it is offline, which could happen when the adapter
  tracked its limit of devices or had no connection to Reeve.

## [1.6.0] - 2026-12-23

### Changed

- Built on Reeve SDK 1.14.1 and packed with Reeve.PluginDev 1.14.1. The plugins need a Reeve host with SDK 1.14.1
  support.

## [1.5.0] - 2026-12-23

### Changed

- Built on Reeve SDK 1.13.0 and packed with Reeve.PluginDev 1.13.0. The plugins need a Reeve host with SDK 1.13.0
  support.

### Fixed

- The adapter reconnects sooner after the Reeve backend it was connected to is lost. It gives up a connection attempt
  after 5 seconds, and drops a session on which Reeve sends nothing for 60 seconds.

## [1.4.0] - 2026-12-15

### Changed

- Built on Reeve SDK 1.9.0 and packed with Reeve.PluginDev 1.9.0. The plugins need a Reeve host with SDK 1.9.0 support.
  An adapter built against SDK 1.9 creates an X-Wing key pair (ML-KEM-768 with X25519): the public key in each state
  frame's `__adapterPubKey` telemetry is 2432 hex characters and a sealed bindkey is 2360. An adapter built against
  SDK 1.8 or earlier still sends a 64-character key and the plugin seals to it as before (184 characters). The longer
  key makes each checkpoint entry and each state frame about 2.4 KB larger, so the observation history holds fewer
  frames.

## [1.3.1] - 2026-12-10

### Changed

- The Bluetooth plugin's command member and the adapter image's build and entrypoint follow the analyser findings
  of the quality gate; the plugins' behaviour is unchanged.

## [1.3.0] - 2026-12-08

### Changed

- Built on Reeve SDK 1.4.0 and packed with Reeve.PluginDev 1.4.0. The plugins need a Reeve host with SDK 1.4.0
  support: their manifests declare `minSdkVersion` 1.4.0 in place of `minBackendVersion`.
- Both plugins are signed with the new ML-DSA-65 publisher key, which a host that adopts SDK 1.4.0 verifies in place
  of the previous Ed25519 key.
- The Release workflow refuses a packed manifest whose `minSdkVersion` differs from the committed one.
- The adapter builds against the `Reeve.Ble.Decoding` project of this repository, which is published to nuget.org
  from here under its own version (see `src/Reeve.Ble.Decoding/CHANGELOG.md`).

## [1.2.2] - 2026-12-06

### Changed

- Both plugins are packed with Reeve.PluginDev 1.3.0, so each packed manifest carries the `declared` section
  the Reeve 1.3.0 platform requires to register a native plugin. The plugins' behaviour is unchanged.
- CI and the Release workflow refuse a packed manifest without the `declared` section.

## [1.2.1] - 2026-12-04

### Fixed

- A device first heard while the adapter had no gateway session, such as one BlueZ already knew when the adapter
  started, is offered as a discovery candidate once the session is up. Before, the candidate was sent before the
  handshake, never reached Reeve, and was not offered again until the adapter restarted.

### Documentation

- The host BlueZ variant cannot run on a host whose D-Bus enforces AppArmor mediation, as Ubuntu's does: the
  container's default AppArmor profile grants no D-Bus access. The operations guide adds a check for it and the
  FAQ names the symptom.

## [1.2.0] - 2026-12-01

### Security

- Only the bundled `bluetoothd` keeps the container's capabilities (`NET_ADMIN`, `NET_RAW`, `NET_BIND_SERVICE`).
  The entrypoint starts the private `dbus-daemon` and the .NET adapter with none, and every process with
  `no_new_privs`, so executing another program gives none of them more capabilities. They still run as uid 0: a
  Reeve workload manifest cannot declare `SETUID` or `SETGID`, which changing user needs.
- Where the kernel offers Landlock, the adapter may write only below its bindkey store and `/tmp`, and
  `dbus-daemon` only below its socket's directory. Sharing uid 0 and a writable root filesystem with `bluetoothd`,
  a compromised adapter could otherwise replace a program `bluetoothd`'s restart loop runs and so reach its
  capabilities. Without Landlock the entrypoint logs a warning and starts them unconfined.
- The private D-Bus bus admits uid 0 only and lets no one own a name other than `org.bluez`; it used to admit
  everyone and allow everything.
- `bluetoothd` runs without `--experimental`, which enabled experimental D-Bus interfaces, drivers and plugins
  that scanning does not use.
- The adapter refuses to start the bundled BlueZ next to a host system bus mounted at `/run/dbus`, because uid 0 on
  the host's bus is root on the host.
- A bindkey store the adapter cannot read fails the start. It used to load empty, and the next save replaced every
  key in it.

### Added

- The **Bluetooth LE (host BlueZ)** plugin, `bluetooth-host`, published as `ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-host`
  with the same version and adapter image as `bluetooth` (manifest `reeve-plugin.host.json`, the same plugin code
  built with `BluetoothBlueZ=host`). The adapter uses the host's `bluetoothd` over the
  host's system bus, mounted read-only, and runs as uid 65532 with no capabilities, without host networking and
  without root. The host needs a user with uid 65532 and the D-Bus policy file
  `deploy/host-bluez/reeve-bluetooth.conf`, which denies that uid everything on `org.bluez` but the calls scanning
  needs (BlueZ's own policy lets every local user call it). The host powers the radio. A Reeve workload's
  privileges are fixed in its manifest and every workload of a manifest is deployed, so it is a second plugin
  rather than a parameter. It keeps its own bindkeys.
- Tests of the adapter image without a radio (`tests/container/test-adapter-image.sh`), run in CI on amd64 and
  arm64: the user, capabilities and `no_new_privs` of every process under each variant's privileges, what a
  compromised adapter may write, discovery starting through the private and through a host bus, the D-Bus policies
  (with BlueZ's own policy on the host), the restart of `bluetoothd`, the entrypoint's refusals and the hand-over
  of a root-owned bindkey store.
- Tests of both manifests with the backend's parser and renderers (`tests/manifest/test_manifests.py`).

### Changed

- The Release workflow packs, signs, validates and publishes both plugins from one tag. The job that holds the
  signing key runs in the `release` environment.
- The image's default user is `reeve` (uid 65532), for the host variant. The bundled variant starts as root as
  before, because its manifest declares `runAsRoot`; started by hand it needs `docker run --user 0`.
- The image carries `libcap2-bin` (`capsh`), which the entrypoint uses to narrow capabilities.
- A bindkey store or master key the adapter does not own and cannot narrow to mode 0600 is rewritten as its own,
  so a store root wrote becomes the host variant's when Reeve gives the volume to its group. Moving it back to the
  bundled variant needs a `chown 0:0` of both files, done outside the container (see the FAQ).
- The adapter powers the radio only when it is off.
- The private bus's machine id is fixed when the image is built, so the entrypoint no longer writes under `/etc`.
- The adapter is a Native AOT binary, `/app/Reeve.Adapters.Bluetooth`, on `runtime-deps` instead of the .NET
  runtime image: the image is 81 MB to pull instead of 122 MB, and carries no .NET runtime and no JIT. The adapter
  starts scanning in about 30 ms instead of 380 ms, and uses about 30 MB of memory instead of 76 MB (amd64). The
  .NET diagnostic tools (`dotnet-counters`, `dotnet-trace`, `dotnet-dump`) do not attach to it.
- The adapter talks to BlueZ through `Tmds.DBus.Protocol`, with proxies generated at build time from
  `src/Reeve.Adapters.Bluetooth/BlueZ/bluez.xml`, instead of `Linux.Bluetooth` (a preview built on Tmds.DBus 0.92,
  which generates its proxies at run time). A dropped D-Bus connection now counts as a lost scan and is re-armed.
- Telemetry values are widened to `int`, `long` or `double` before they are published. Without the reflection
  fallback a Native AOT binary lacks, a `short`, `ushort` or `uint` (the RSSI in discovery metadata, MiBeacon
  illuminance and conductivity) failed to serialise.

### Fixed

- Stopping the adapter no longer ends in an unhandled exception (exit 134, 139 in a container): the discovery hook
  was disposed twice.

## [1.1.0] - 2026-12-01

### Changed

- Built against the Reeve 1.1.0 SDK. The plugin needs Reeve 1.1.0 or later (`minBackendVersion` 1.1.0).
- Releases are packed with `Reeve.PluginDev` 1.1.0. It signs a digest of every file in the build
  (`reeve-build-v1`), not only the entry DLL. A Reeve 1.1.0 host treats a multi-file build signed over the entry
  DLL alone as unsigned.

## [1.0.2] - 2026-12-01

### Security

- The plugin bounds what it holds about the BLE devices it hears to 2048 devices. That covers the device list, the
  adapter keys and the record of which bindkeys were delivered. Any transmitter in radio range can claim a new
  address for every advertisement, and the plugin runs in the host process, so these maps used to grow without
  limit. When the list is full, the device heard least recently is dropped, so a sensor that keeps advertising stays,
  and a dropped sensor that returns keeps its name. A checkpoint is restored within the same bounds.
- A bindkey set for a device whose adapter key was dropped is still delivered when the device is next heard.
- The plugin no longer holds the adapter's hashed discovery candidates, which no bindkey action can use.
- A device's advertised name is shown without control, formatting or other invisible characters, and is capped at
  64 code points. The **Bluetooth** view escapes it, so a name cannot render as a link, an image or a forged table
  row. The bindkey actions list it on one line.
- The adapter keeps its bindkey store and master key readable by their owner only. New files are created that way
  from the first byte, and files left by an earlier version are narrowed on start. Before logging an advertised
  name, the adapter replaces its line breaks and other control characters.
- Base images and the Dockerfile frontend are pinned by digest in the adapter image, and every action is pinned to
  a commit in the workflows. Renovate keeps both pins current. Checkouts no longer keep the job token.
- In the release workflow, only the two steps that use the plugin signing key receive it, and the key file is
  readable by its owner only.

## [1.0.1] - 2026-11-29

### Added

- The adapter image is published for `linux/arm64` as well as `linux/amd64`, as one multi-architecture image
  index. The plugin pins the index digest and declares both platforms.

## [1.0.0] - 2026-11-28

First public release, for Reeve 1.0.0.

### Added

- The Bluetooth LE plugin (`ghcr.io/reeve-iot/reeve-plugin-bt`) and its adapter image
  (`ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-adapter`), built against the Reeve 1.0.0 SDK. The plugin needs
  Reeve 1.0.0 or later.
- Passive decoding of Xiaomi MiBeacon temperature, humidity, illuminance and battery readings, and of
  unencrypted BTHome v2 advertisements.
- Bindkeys for encrypted MiBeacon sensors, set and removed with the **Set device bindkey** and **Remove device
  bindkey** instance actions, stored encrypted and delivered to every adapter that hears the device.
- The adapter keeps BLE discovery running across radio loss, reports `Degraded` while it is not scanning, and the
  plugin's health follows the adapter's radio.
- The `reeve_ble_adapters_online` gauge.
