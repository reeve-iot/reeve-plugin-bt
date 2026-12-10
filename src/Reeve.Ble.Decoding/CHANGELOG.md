# Changelog

All notable changes to Reeve.Ble.Decoding are recorded here, following
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The library is released on its own, under a
`ble-decoding/vX.Y.Z` tag, independently of the Bluetooth plugin.

## [1.4.1] - 2026-12-10

### Changed

- An internal member of the telemetry accumulator no longer shares its name with a field of its nested state type.
  The public API and the behaviour are unchanged.

## [1.4.0] - 2026-12-08

### Changed

- The library moved from the Reeve platform repository into reeve-plugin-bt, with its history. The public API is
  unchanged from 1.3.0, and the package still targets `net11.0`.
- It is released from this repository, with a version of its own.
