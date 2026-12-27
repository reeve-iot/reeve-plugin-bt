# Changelog

All notable changes to Reeve.Ble.Decoding are recorded here, following
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The library is released on its own, under a
`ble-decoding/vX.Y.Z` tag, independently of the Bluetooth plugin.

## [1.5.0] - 2026-12-27

### Added

- `SwitchBotDecoder` decodes the readings SwitchBot sensors broadcast: the meters (Meter, Meter Plus,
  Indoor/Outdoor Thermo-Hygrometer, Meter Pro, Meter Pro CO2), the Hub 2, and the motion, contact and water leak
  sensors. It reads the model from the service data, so an advertisement without service data is not decoded. A
  host that receives the advertisement and the scan response separately has to hand the decoder both together.
  Besides the readings the other decoders produce, it reports `co2` (capability `Co2`), `motion` (`Motion`),
  `contact` (`Contact`), `leak` (`Leak`), `tamper` (`Tamper`) and `battery_low` (`BatteryLow`).
- `IbeaconDecoder` decodes iBeacon frames: `presence`, `ibeacon_uuid`, `ibeacon_major`, `ibeacon_minor`,
  `measured_power` and an estimated `distance` in metres, with the capability `IBeacon`. Register it after the
  sensor decoders. A beacon may change everything but `presence` with every frame; `IbeaconDecoder.DetailKeys` names
  those keys for a host that publishes on change. The decoder never reports `presence` false: a host that stops
  hearing the beacon does that itself, under `IbeaconDecoder.PresenceKey`.

## [1.4.1] - 2026-12-10

### Changed

- An internal member of the telemetry accumulator no longer shares its name with a field of its nested state type.
  The public API and the behaviour are unchanged.

## [1.4.0] - 2026-12-08

### Changed

- The library moved from the Reeve platform repository into reeve-plugin-bt, with its history. The public API is
  unchanged from 1.3.0, and the package still targets `net11.0`.
- It is released from this repository, with a version of its own.
