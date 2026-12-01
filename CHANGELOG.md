# Changelog

All notable changes to this project are recorded here, following
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The plugin and the adapter image are released together
under one `vX.Y.Z` tag.

## [1.0.2] - 2026-12-01

### Security

- The plugin bounds what it holds about BLE devices it hears: at most 2048 devices and 2048 adapter keys. Any
  transmitter in radio range can claim a new address for every advertisement, and the plugin runs in the host
  process, so the maps used to grow without limit. Unclassified devices are evicted first; classified sensors stay.
- The plugin no longer holds the adapter's hashed discovery candidates, which no bindkey action can use.
- A device's advertised name is shown without its control and formatting characters and capped at 64 characters.
  The **Bluetooth** view escapes it, so a name cannot render as a link, an image or a forged table row, and the
  bindkey actions list it on one line.
- The adapter creates its bindkey store and its master key readable by their owner only from the first byte, and
  replaces line breaks and other control characters in advertised names before it logs them.
- The adapter image pins its base images and the Dockerfile frontend by digest, and the workflows pin every action
  to a commit. Renovate keeps both pins current.
- The release workflow gives the plugin signing key only to the two steps that use it, and writes the key file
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
