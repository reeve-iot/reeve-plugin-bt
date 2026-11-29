# Changelog

All notable changes to this project are recorded here, following
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The plugin and the adapter image are released together
under one `vX.Y.Z` tag.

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
