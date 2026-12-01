# Reeve Bluetooth LE

Bluetooth Low Energy integration for [Reeve](https://github.com/reeve-iot/reeve). It reads passive BLE sensors
(Xiaomi MiBeacon and BTHome v2 advertisements) through a local radio and brings them into Reeve as devices.

The integration has two parts that are released together:

| Part | What it is |
|---|---|
| Plugin (`src/Reeve.Plugins.Bluetooth`) | An in-process plugin that the Reeve backend loads. It turns the adapter's reports into devices, keeps bindkeys for encrypted sensors and sends them to the adapter. Published as an OCI artifact, `ghcr.io/reeve-iot/reeve-plugin-bt`. |
| Adapter (`src/Reeve.Adapters.Bluetooth`) | A sidecar container that runs next to the radio. It scans with its own BlueZ stack (a private `bluetoothd` and `dbus-daemon` inside the container), decodes advertisements and reports to the backend over the workload gateway. Published as a container image, `ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-adapter`. |

The integration only reads sensors. No Bluetooth device can be controlled through it.

## Requirements

- Reeve 1.1.0 or later, with a workload provider (Kubernetes, Docker or Manual) for the adapter.
- A 64-bit Linux node (`linux/amd64` or `linux/arm64`) with a Bluetooth LE radio, built in or a USB dongle. The host needs no
  `bluetoothd` and no D-Bus mount, and no other `bluetoothd` may use the same radio.
- The adapter runs as root with host networking and the capabilities `NET_ADMIN`, `NET_RAW` and
  `NET_BIND_SERVICE`. The plugin manifest declares all of them, and Reeve asks for consent at install.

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
