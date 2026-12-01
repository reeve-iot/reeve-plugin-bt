# Changelog

All notable changes to this project are recorded here, following
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The plugin and the adapter image are released together
under one `vX.Y.Z` tag.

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
