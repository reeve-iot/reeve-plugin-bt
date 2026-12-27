# Reeve.Ble.Decoding

Reeve.Ble.Decoding decodes Bluetooth LE advertisements: encrypted MiBeacon, BTHome v2, SwitchBot sensors, iBeacon, and raw GAP data, with a per-address telemetry accumulator.

Install it from NuGet:

```
dotnet add package Reeve.Ble.Decoding
```

The ESPHome plugin's Bluetooth proxy and the Bluetooth plugin share it, so both decode identically.

Source, documentation and issues: https://github.com/reeve-iot/reeve-plugin-bt

Licensed under the MIT license.

The SwitchBot decoder follows SwitchBot's published BLE API (https://github.com/OpenWonderLabs/SwitchBotAPI-BLE)
and, for what that leaves out (the manufacturer data layout and the Hub 2 light level table), the behaviour of
PySwitchbot (https://github.com/sblibs/pySwitchbot, MIT, Copyright (c) 2018 Daniel Høyer Iversen).

The iBeacon decoder follows the iBeacon frame layout and estimates distance as ibeacon-ble does
(https://github.com/Bluetooth-Devices/ibeacon-ble, MIT, Copyright (c) 2022 J. Nick Koston), from which it also
takes the list of beacons that carry measurements instead of an identity.
