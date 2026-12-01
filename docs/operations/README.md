# Operations

How to install, configure, upgrade and back up the Bluetooth LE integration.

## Requirements

- Reeve 1.1.0 or later. The plugin's floor is the `minBackendVersion` in `reeve-plugin.json`. The plugin needs
  the permissions `storage`, `workloads.deploy` and `workloads.command`.
- A 64-bit Linux node (`linux/amd64` or `linux/arm64`) with a working BLE radio, built in or a USB dongle (`hciconfig` lists it as an
  `hciN`). The adapter runs its own BlueZ inside the container, so the host needs no `bluetoothd` and no D-Bus
  mount. No other `bluetoothd` may be bound to the same radio; the symptom is `l2cap EADDRINUSE`.
- Host networking, a root container and the capabilities `NET_ADMIN`, `NET_RAW` and `NET_BIND_SERVICE`. Host
  networking is needed because the kernel's Bluetooth HCI socket belongs to the host's network namespace.
- Nodes that can pull `ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-adapter`. To pull through a mirror, copy the
  whole multi-architecture index with every platform so that its digest stays unchanged (for example with
  `oras cp` or `skopeo copy --all`; a copy of one platform has another digest), and add the registry to Reeve's
  `Mirrors` setting (see
  [selection](https://github.com/reeve-iot/reeve/blob/main/docs/operations/workloads-configuration.md#selection)
  in the Reeve documentation).
- A persistent volume for the bindkey store (see [Backup](#backup)).

## Installation

Install the plugin from its OCI artifact, `ghcr.io/reeve-iot/reeve-plugin-bt`, from the marketplace or as your
own OCI repository. The `deployment` section of `reeve-plugin.json` declares the `ble-adapter` workload, and
Reeve deploys and reconciles it, issuing the adapter's gateway credentials per instance.

| Property | Value |
|---|---|
| Workload | `ble-adapter`, kind `single-node`, image platforms `linux/amd64` and `linux/arm64` |
| Network | `hostNetwork: true` |
| Privileges | capabilities `NET_ADMIN`, `NET_RAW`, `NET_BIND_SERVICE`; `runAsRoot: true` |
| Volume | `bindkeys`, 64Mi, mounted at `/data`, criticality `recoverable` |
| Health | `adapter-session`, heartbeat every 30 s |
| Permissions | `storage`, `workloads.deploy`, `workloads.command`, all required |

The bindkey volume holds the adapter's bindkey store and the master key that decrypts it. If the volume is lost,
the keys set through Reeve are not lost: the plugin hands them to the restarted adapter as its devices are heard.
Until then the encrypted sensors do not decode.

On Kubernetes, label each node that has a radio and set the `nodeSelector` parameter to match:

```bash
kubectl label node <node> reeve-iot.dev/ble=true
```

Under the Manual workload provider, Reeve renders the adapter's deployment for you to apply yourself; see
[workload configuration](https://github.com/reeve-iot/reeve/blob/main/docs/operations/workloads-configuration.md)
in the Reeve documentation.

### Parameters

Set these when you install or edit the plugin instance. The manifest passes each one to the adapter as an
environment variable.

| Parameter | Environment variable | Default | Effect |
|---|---|---|---|
| `nodeSelector` | none | empty | Kubernetes cannot tell which nodes have a Bluetooth radio. With an empty selector the adapter can land on a node without one, where it reports `Degraded`. Leave it empty only when every schedulable node has a radio; otherwise label the radio nodes and set a selector such as `reeve-iot.dev/ble=true`. Pin to one node when the bindkey volume is node-local. |
| `adapterName` | `Bluetooth__AdapterName` | `auto` | BlueZ adapter to scan on. `auto` picks the first available one. The `hciN` index can change across restarts, so set a specific `hciN` only to force a particular radio. |
| `minRssiDbm` | `Bluetooth__MinRssiDbm` | `-100` | Advertisements weaker than this are ignored. |
| `offlineTimeoutMinutes` | `Bluetooth__OfflineTimeoutMinutes` | `10` | Minutes without an advertisement before a device is reported offline. |
| `rawAdvertisementLogging` | `Bluetooth__RawAdvertisementLogging` | `false` | Logs, at `Information` level, each device the adapter announces (vendor and product) and each device that goes offline. For debugging. |

Reeve also sets `REEVE_GATEWAY_URL`, `REEVE_WORKLOAD_TOKEN`, `REEVE_SPEC_HASH` and `REEVE_INSTANCE_ID`, and the
manifest fixes `Bluetooth__BindkeyStorePath` to `/data/bindkeys.dat`.

## Configuration reference

### Adapter

The adapter reads the `Bluetooth` configuration section, in environment form `Bluetooth__<Name>`. In a managed
deployment only the variables above are set. The gateway settings come from the `REEVE_*` variables, which take
precedence over `Bluetooth__GatewayUrl`, `Bluetooth__WorkloadToken` and `Bluetooth__SpecHash`.

| Option | Default | Description |
|---|---|---|
| `AdapterName` | `auto` | BLE adapter to scan on. `auto` or empty picks the first available one. |
| `InstanceId` | host name | Must match the instance id in the gateway URL and the token. |
| `HealthPublishInterval` | `00:00:30` | How often the adapter sends a health report. |
| `MinRssiDbm` | `-100` | Signal floor for discovered devices. |
| `OfflineTimeoutMinutes` | `10` | Minutes of silence before a tracked device is reported offline. |
| `ForgetAfterHours` | `24` | Hours of silence before a tracked device is forgotten and leaves the reconnect snapshot. |
| `MaxTrackedDevices` | `512` | Most devices held at once. The least recently heard one makes room. The limit keeps the reconnect snapshot under the gateway's 1 MiB frame limit. |
| `RawAdvertisementLogging` | `false` | Log each device announcement and each device going offline. |
| `BleDiscoveryEnabled` | `true` | Publish discovery candidates for devices with a stable address. |
| `BindkeyStorePath` | `/var/lib/reeve-bluetooth/bindkeys.dat` | Encrypted bindkey store. The master key is written beside it as `<path>.key`, so the path must be on a persistent volume. |

### Supported devices

- Xiaomi MiBeacon sensors that advertise temperature, humidity, illuminance or battery, for example LYWSD03MMC,
  LYWSD02, MJWSD05MMC and HHCCJCY01 (Flower Care). Decoding goes by the reading, not by the model. The adapter
  also decodes soil moisture, conductivity and smoke, but the plugin does not turn them into device features, so
  they do not appear in Reeve.
- BTHome v2, unencrypted advertisements: temperature, humidity and battery. An encrypted BTHome advertisement is
  not decoded, even with a bindkey.

Other advertisements are not tracked (see the
[FAQ](../faq.md#why-does-a-nearby-phone-or-beacon-never-appear-as-a-device)). No device can be controlled: a
device command sent to a Bluetooth device fails.

## Bindkeys

Encrypted Xiaomi MiBeacon sensors need a per-device AES bindkey before their readings decode. Set it with the
**Set device bindkey** action on the Bluetooth plugin instance and remove it with **Remove device bindkey**. The
device is given by its MAC address (`AA:BB:CC:DD:EE:FF`) and the key as 32 hexadecimal characters.
Instance actions require the `integrations.manage` permission, so anyone who may configure plugins may set a
bindkey. The plugin's bindkeys view lists the discovered devices and whether each has a key; it never shows the
key itself.

Reeve stores the key first, encrypted, then seals it to the adapter's public key and sends it. The key never
travels unencrypted.

The set action reports success when the key was sent to the online adapters. It does not wait for an adapter to
confirm that it stored the key. When no adapter is online, the device has not been heard yet, or the send failed,
the key is still saved but the action reports an error. The plugin sends the saved key when the device is next
heard, on the backend replica that holds the adapter's session; with several replicas, run the action again
while the adapter is online and the device is advertising. An adapter that restarts receives every saved key,
sealed to its new key pair, as its devices are heard.

A key is sealed to the public key of the adapter that last reported the device. With several adapter instances
the others cannot open it and log an error; each gets the key sealed to its own public key when it reports the
device.

The remove action deletes the stored key and sends every online adapter the removal. It reports an error when the
send to an online adapter failed or no adapter was online. An adapter that was offline keeps the key until you
run the removal again while it is online.

The adapter stores keys encrypted in `bindkeys.dat`, with the master key beside it in `bindkeys.dat.key`
(mode 0600). Keep both on the same persistent volume: without either one the adapter cannot read its keys, and
the encrypted sensors stay undecoded until the plugin has handed the keys back.

## Remote dongle over USB/IP

The dongle does not have to sit in the machine that runs the adapter. USB/IP exports it over TCP, and once it is
attached on the adapter's host it appears there as an ordinary `hciN`. The attach loads a kernel module and
writes to sysfs, so it is a host step, not something the container does. Run it once by hand or from a systemd
unit; it survives adapter restarts.

```bash
# On the machine that exports the dongle:
sudo modprobe usbip-host
sudo usbipd -D
usbip list -l
sudo usbip bind -b <busid>

# On the adapter host (needs usbip, hciconfig and modprobe):
sudo ./deploy/usbip-attach-host.sh <exporter-host> <busid>
```

The script loads `vhci-hcd`, attaches the device, waits for the new `hciN` and prints its name. Leave
`adapterName` at `auto`, or set it to that name to force this radio.

## Upgrading

Upgrading the plugin installs a new OCI artifact, and Reeve redeploys the adapter from the image digest stamped
into that release. The plugin and the adapter always come from the same `vX.Y.Z` release.

Install a version whose `minBackendVersion` your Reeve satisfies. The bindkey volume carries over; do not delete
it.

## Backup

Back up the bindkey volume, `bindkeys.dat` and `bindkeys.dat.key` together. Reeve also keeps its own encrypted
copy of each key in plugin storage and hands the keys to a fresh adapter, but until it has done so the encrypted
sensors do not decode.

## Observability

The plugin reports one metric through Reeve's metrics pipeline:

- `reeve_ble_adapters_online{instance_id}`: the number of distinct adapter public keys seen on device state
  reports in the last 2 minutes. An adapter that hears no supported sensor counts as 0. Each backend replica
  reports its own value for each plugin instance.

The adapter itself exports no metrics.

The plugin's health is `Degraded` while any adapter's radio is not online, with the adapter's reason, and when the
plugin was not granted `workloads.command`. Otherwise it is `Healthy`, with the number of adapters that reported
in the last 2 minutes.

The bindkey actions write the audit events `BluetoothBindkeySet` and `BluetoothBindkeyCleared` with the device id
and the outcome. The bindkey itself is never logged.

## Troubleshooting

See the [FAQ](../faq.md) for symptoms and fixes: an offline or degraded adapter, devices that never appear or
never update, bindkey errors and adapter crash loops.
