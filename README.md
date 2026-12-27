# Reeve Bluetooth LE

Bluetooth Low Energy integration for [Reeve](https://github.com/reeve-iot/reeve). It reads passive BLE sensors
(Xiaomi MiBeacon, BTHome v2 and SwitchBot advertisements) and iBeacon tags through a local radio and brings them
into Reeve as devices.

The integration has two parts that are released together:

| Part | What it is |
|---|---|
| Plugin (`src/Reeve.Plugins.Bluetooth`) | An in-process plugin that the Reeve backend loads. It turns the adapter's reports into devices, keeps bindkeys for encrypted sensors and sends them to the adapter. Published as two plugins built from the same code, one per way of running BlueZ (see below): **Bluetooth LE** (`bluetooth`, `ghcr.io/reeve-iot/reeve-plugin-bt`) and **Bluetooth LE (host BlueZ)** (`bluetooth-host`, `ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-host`). |
| Adapter (`src/Reeve.Adapters.Bluetooth`) | A sidecar container that runs next to the radio. It scans with its own BlueZ stack (a private `bluetoothd` and `dbus-daemon` inside the container) or with the host's, decodes advertisements and reports to the backend over the workload gateway. Published as a container image, `ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-adapter`. |

The integration only reads sensors. No Bluetooth device can be controlled through it.

## Requirements

- A Reeve host that provides SDK 1.16.0 or a later 1.x, with a workload provider (Kubernetes, Docker or Manual)
  for the adapter.
- A 64-bit Linux node (`linux/amd64` or `linux/arm64`) with a Bluetooth LE radio, built in or a USB dongle.
- One of the two plugins, which differ in where BlueZ runs and so in the adapter's privileges:

  | | **Bluetooth LE** (`bluetooth`): bundled BlueZ | **Bluetooth LE (host BlueZ)** (`bluetooth-host`) |
  |---|---|---|
  | BlueZ | a private `bluetoothd` and `dbus-daemon` in the container; the host needs neither, and no other `bluetoothd` may use the radio | the host's `bluetoothd`, over the host's system bus, mounted read-only |
  | Container | starts as root, host networking, `NET_ADMIN`, `NET_RAW`, `NET_BIND_SERVICE` | uid 65532, no capabilities, no host networking |
  | Processes | `bluetoothd` keeps the three capabilities; `dbus-daemon` and the adapter run with none, still as uid 0, and (with Landlock) write only below their own directories | the adapter alone, as uid 65532, with none |
  | Host setup | none | a user with uid 65532 and a D-Bus policy file |

  Each manifest declares what its container needs, and Reeve asks for consent at install. Every process runs with
  `no_new_privs`. See [Privileges](docs/operations/README.md#privileges) and
  [Host BlueZ](docs/operations/README.md#host-bluez). Both are released together, under the same version, with the
  same adapter image.

## Installation

Install the **Bluetooth LE** plugin from the Reeve plugin marketplace, which lists the official index,
or add the OCI repository `ghcr.io/reeve-iot/reeve-plugin-bt` yourself. Reeve then deploys the adapter from the
image digest stamped into the plugin release.

On Kubernetes, label the nodes that carry a radio and set the plugin's `nodeSelector` parameter to match:

```bash
kubectl label node <node> reeve-iot.dev/ble=true
```

Encrypted Xiaomi sensors also need their bindkey. Set it with the **Set device bindkey** action on the plugin
instance.

## Supported devices

- Xiaomi MiBeacon sensors that advertise temperature, humidity, illuminance or battery, for example LYWSD03MMC,
  LYWSD02, MJWSD05MMC and HHCCJCY01 (Flower Care). Decoding goes by the reading, not by the model.
- BTHome v2, unencrypted: temperature, humidity and battery.
- SwitchBot sensors: the meters (Meter, Meter Plus, Indoor/Outdoor Thermo-Hygrometer, Meter Pro, Meter Pro CO2),
  the Hub 2's own readings, and the motion, contact and water leak sensors. SwitchBot devices that need a
  connection to be useful (bots, curtains, plugs, locks, lights) are not reported.
- iBeacon tags with a public or static address: presence, and an estimated distance.

## Reeve.Ble.Decoding

The BLE advertisement decoders (encrypted MiBeacon, BTHome v2, SwitchBot sensors, iBeacon, raw GAP data and the per-address telemetry
accumulator) live in [src/Reeve.Ble.Decoding](src/Reeve.Ble.Decoding) and are published to nuget.org as
[Reeve.Ble.Decoding](https://www.nuget.org/packages/Reeve.Ble.Decoding). The Bluetooth adapter builds against the
project; other Reeve plugins that decode the same advertisements install the package. The library has a version
of its own, `ReeveBleDecodingVersion` in `Directory.Build.props`, and a changelog next to it. A
`ble-decoding/vX.Y.Z` tag on `main` releases it, independently of the plugin's `vX.Y.Z` tag, as
described in [CONTRIBUTING.md](CONTRIBUTING.md#releasing-reevebledecoding).

## Documentation

- [Operations](docs/operations/README.md): install,
  parameters, configuration, bindkeys, upgrades, backup and metrics.
- [Architecture](docs/architecture/README.md): how the
  plugin and the adapter work together.
- [FAQ](docs/faq.md): known problems and their fixes.
- [Contributing](CONTRIBUTING.md): building, testing and
  releasing.

## Licence

MIT, see [LICENSE](LICENSE). The third-party works the release artifacts carry are described in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
