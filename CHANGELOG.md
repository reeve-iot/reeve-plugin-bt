# Changelog

All notable changes to this project are recorded here, following
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The plugin and the adapter image are released together
under one `vX.Y.Z` tag.

## [Unreleased]

Not to be released before the hardware test below has passed.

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
- Built against the Reeve 1.2.0 SDK. The plugin needs Reeve 1.2.0 or later (`minBackendVersion` 1.2.0), whose
  `Reeve.Adapters.Protocol` serialises every .NET numeric primitive in the Native AOT adapter, so decoder values
  such as MiBeacon illuminance and conductivity are published with their own type.

### Fixed

- Stopping the adapter no longer ends in an unhandled exception (exit 134, 139 in a container): the discovery hook
  was disposed twice.

### Hardware test (4 December)

Not checked without a radio. Run each with a real dongle before tagging a release:

- [ ] Bundled, Docker: the adapter reports `Online`; BLE scan finds a Xiaomi and a BTHome sensor and their readings
      arrive. `/proc/<pid>/status` shows `CapEff` 0x3400 for `bluetoothd` only, 0 for `dbus-daemon` and the
      adapter (`Reeve.Adapters.`). The adapter's log says `Landlock on` on the test host's kernel.
- [ ] Bundled, arm64 (e.g. a Raspberry Pi): the Native AOT adapter starts, scans and decodes as on amd64.
- [ ] Bundled: `bluetoothd` registers the controller of a dual-mode dongle (no "Failed to create GATT database"),
      without `--experimental`.
- [ ] Bundled: connecting to a device through the bundled BlueZ (e.g. `bluetoothctl connect` in the container)
      works with the narrowed capabilities, or fails only as it did before.
- [ ] Bundled: set a bindkey for an encrypted MiBeacon sensor; its readings decode; they still decode after the
      adapter restarts.
- [ ] Bundled: kill `bluetoothd` in the container; it restarts with the same capabilities and scanning resumes
      (health back to `Online`).
- [ ] Bundled: unplug and replug the dongle; scanning resumes.
- [ ] Bundled, Kubernetes: the same scan works from the pod.
- [ ] Host, Docker: with the host's `bluetoothd`, the uid 65532 user and the policy file, the adapter scans as uid
      65532 with no capabilities and without host networking; a bindkey set through Reeve decodes. The host's
      paired devices stay paired while the adapter runs (the policy refuses `RemoveDevice`).
- [ ] Host: with the host's radio powered off, the adapter reports `Degraded` (`AccessDenied`) and starts scanning
      once `bluetoothctl power on` has run on the host.
- [ ] Host, Kubernetes: the same on a node prepared as documented, with `runAsNonRoot` and `fsGroup` 65532.
- [ ] Host: a bindkey volume from the bundled variant is taken over (files become uid 65532, mode 0600) and its
      keys still decode.
- [ ] Both plugins install side by side from their OCI artifacts (`bluetooth`, `bluetooth-host`), each with its own
      adapter instance.
- [ ] Bundled without `NET_RAW`: run the bundled adapter with only `NET_ADMIN` and `NET_BIND_SERVICE` (drop
      `NET_RAW` from `cap_add`, and from `BLUEZ_CAPS` in the entrypoint) and repeat the scan, connect, bindkey and
      `bluetoothd`-restart checks above. If they all pass, remove `NET_RAW` from `reeve-plugin.json` and
      `BLUEZ_CAPS` before tagging.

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
