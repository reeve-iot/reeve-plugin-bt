# Operations

How to install, configure, upgrade and back up the Bluetooth LE integration.

## Requirements

- A Reeve host that provides SDK 1.14.1 or a later 1.x. The plugin's floor is the `minSdkVersion` in
  `reeve-plugin.json`. The plugin needs the permissions `storage`, `workloads.deploy` and `workloads.command`.
  The adapter's post-quantum key makes every state frame about 2.4 KB larger and each device's checkpoint entry about
  2.4 KB larger (about 5 MB at 2048 devices), so Reeve's observation history holds fewer frames per stream.
- A 64-bit Linux node (`linux/amd64` or `linux/arm64`) with a working BLE radio, built in or a USB dongle (`hciconfig` lists it as an
  `hciN`).
- One of the two variants of the plugin (see [Privileges](#privileges)):
  - **Bundled BlueZ** (`reeve-plugin.json`, the default). The adapter runs its own BlueZ inside the container, so
    the host needs no `bluetoothd` and no D-Bus mount. No other `bluetoothd` may be bound to the same radio; the
    symptom is `l2cap EADDRINUSE`. It needs host networking, because the kernel's Bluetooth sockets belong to the
    host's network namespace, a container that starts as root, and the capabilities `NET_ADMIN`, `NET_RAW` and
    `NET_BIND_SERVICE`.
  - **Host BlueZ** (`reeve-plugin.host.json`). The adapter uses the host's `bluetoothd` over the host's system
    bus, and runs as uid 65532 with no capabilities and no host networking. The host needs `dbus-daemon`,
    `bluetoothd`, a user with uid 65532 and a D-Bus policy file; see [Host BlueZ](#host-bluez).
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
| Network | bundled: `hostNetwork: true`; host BlueZ: the cluster network |
| Privileges | bundled: capabilities `NET_ADMIN`, `NET_RAW`, `NET_BIND_SERVICE`, `runAsRoot: true`; host BlueZ: no capabilities, `hostDbus: true`, `fsGroup: 65532` |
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

Both variants need a Kubernetes namespace whose Pod Security admission level allows them: the bundled variant
uses host networking and the host BlueZ variant a `hostPath` mount, and the `baseline` level allows neither.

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

The host BlueZ variant has one more:

| Parameter | Environment variable | Default | Effect |
|---|---|---|---|
| `dbusHostPath` | `REEVE_BT_HOST_DBUS_DIR` | `/var/run/dbus` | The host directory that holds the system bus socket (`system_bus_socket`). Reeve mounts it read-only at the same path in the container. |

Reeve also sets `REEVE_GATEWAY_URL`, `REEVE_WORKLOAD_TOKEN`, `REEVE_SPEC_HASH` and `REEVE_INSTANCE_ID`, and the
manifest fixes `Bluetooth__BindkeyStorePath` to `/data/bindkeys.dat` and `REEVE_BT_BLUEZ_SOURCE` to `bundled` or
`host`.

## Privileges

What runs in the adapter's container, as which user, with which capabilities and where it may write. Every process
runs with `no_new_privs`, so executing another program never gives it more capabilities than it holds.

| Variant | Process | User | Capabilities | May write (Landlock) |
|---|---|---|---|---|
| Bundled BlueZ | `bluetoothd` and the loop that restarts it | root (uid 0) | `NET_ADMIN`, `NET_RAW`, `NET_BIND_SERVICE` | wherever root may |
| Bundled BlueZ | `dbus-daemon` (the container's private bus) | root (uid 0) | none | `/run/reeve-dbus` |
| Bundled BlueZ | the .NET adapter | root (uid 0) | none | `/data`, `/tmp` |
| Host BlueZ | the .NET adapter, the only process | `reeve` (uid 65532, gid 65532) | none, and an empty bounding set | `/data`, `/tmp` |

The bundled variant's container starts as root with `NET_ADMIN`, `NET_RAW` and `NET_BIND_SERVICE`, which Reeve
asks you to consent to at install. Its entrypoint then leaves those capabilities to `bluetoothd` alone. Its
processes keep uid 0: a Reeve workload manifest cannot declare `SETUID` or `SETGID`, which changing user needs.
Because they share uid 0 and a writable root filesystem, the capabilities only keep a compromised adapter from
`bluetoothd`'s if the adapter also cannot write the programs `bluetoothd` runs. Landlock does that, where the
kernel offers it (Linux 5.13 or later with `landlock` in `/sys/kernel/security/lsm`); the adapter's log says
`Landlock on` or warns that it is off. To run the adapter without root at all, use the host BlueZ variant. The
[architecture overview](../architecture/README.md#privileges) explains the details.

Without Landlock the adapter still starts, and the capabilities are still narrowed as in the table, but the
adapter and `dbus-daemon` may then write wherever root may in the container. What that loses: a compromised
adapter could replace a program or library that `bluetoothd`'s restart loop runs (or that the entrypoint runs when
Docker restarts the container), and so get `bluetoothd`'s `NET_ADMIN`, `NET_RAW` and `NET_BIND_SERVICE` on the
host's network namespace. To check a node, read the adapter's log at start:

```text
[reeve-bt-entrypoint] launching adapter without capabilities (... Landlock on)
[reeve-bt-entrypoint] WARNING: the kernel offers no Landlock here, ...
```

or run `cat /sys/kernel/security/lsm` on the node and look for `landlock`. With Kubernetes, the container
runtime's seccomp profile must also let the `landlock_*` system calls through; the log line is the one to trust.

## Host BlueZ

The **Bluetooth LE (host BlueZ)** plugin (`bluetooth-host`, OCI artifact
`ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-host`, manifest `reeve-plugin.host.json`) uses the host's
`bluetoothd` instead of a bundled one, and runs the adapter as uid 65532 with no capabilities, without host
networking and without root. It is the same plugin code as **Bluetooth LE** (`bluetooth`) under another plugin type,
released with it under the same version and with the same adapter image. Install it from the marketplace or from
its OCI repository.

Both plugins can be installed in one Reeve, but not on one radio: the bundled `bluetoothd` must not share a radio
with the host's. Each plugin keeps its own bindkeys, because Reeve stores a plugin's data under its type: moving
sensors from `bluetooth` to `bluetooth-host` means setting their bindkeys again with **Set device bindkey**.

Prepare every node that may run the adapter (with Kubernetes, every node the `nodeSelector` matches):

1. Run BlueZ: `bluetoothd` on the system bus, with the radio. On most distributions:

   ```bash
   sudo apt install bluez            # or dnf, pacman, apk
   sudo systemctl enable --now bluetooth
   bluetoothctl list                 # lists the controller
   ```

2. Create a system user with uid 65532. `dbus-daemon` refuses connections from a uid the host does not know,
   whatever its policy says. The name does not matter; skip this step if uid 65532 exists already.

   ```bash
   sudo useradd --system --uid 65532 --user-group --no-create-home --shell /usr/sbin/nologin reeve-bluetooth
   ```

3. Narrow what uid 65532 may do on `org.bluez`. BlueZ's own policy lets every local user call it; install
   [deploy/host-bluez/reeve-bluetooth.conf](../../deploy/host-bluez/reeve-bluetooth.conf), which leaves uid 65532
   only what scanning needs: reading BlueZ's objects and properties, and the discovery filter and discovery of an
   adapter. It cannot power the radio or change any other property, pair, connect, remove a device, register an
   agent or a profile, or own a name. Then reload the bus:

   ```bash
   sudo install -m 0644 reeve-bluetooth.conf /etc/dbus-1/system.d/reeve-bluetooth.conf
   sudo systemctl reload dbus
   ```

4. Check that uid 65532 can reach BlueZ:

   ```bash
   sudo -u reeve-bluetooth dbus-send --system --print-reply --dest=org.bluez / \
     org.freedesktop.DBus.ObjectManager.GetManagedObjects
   ```

   The reply lists `/org/bluez/hci0`. A refused connection means the user from step 2 is missing; `AccessDenied`
   means the host's own policy is stricter than BlueZ's and the file is not installed or the bus was not reloaded.

5. Check the same from a container, which runs under the container runtime's default AppArmor profile:

   ```bash
   docker run --rm --user 65532:65532 -v /run/dbus:/var/run/dbus:ro --entrypoint dbus-send \
     ghcr.io/reeve-iot/reeve-plugin-bt/bluetooth-adapter --system --print-reply --dest=org.bluez / \
     org.freedesktop.DBus.ObjectManager.GetManagedObjects
   ```

   If this fails while step 4 succeeded, with `Sender is not authorized to send message` or a connection closed
   by the bus, the host's bus mediates D-Bus with AppArmor (Ubuntu's does by default) and the default profile
   allows no D-Bus. The host's audit log shows `apparmor="DENIED" operation="dbus_method_call"`. Go on with step 6.
   Otherwise skip it.

6. Only when step 5 failed: run the adapter under the profile
   [deploy/host-bluez/reeve-bluetooth-host.apparmor](../../deploy/host-bluez/reeve-bluetooth-host.apparmor). It keeps
   the rules of the runtime's default profile and adds only D-Bus: connecting to the system bus, calling `org.bluez`,
   and receiving replies and signals. Load it on every node that may run the adapter:

   ```bash
   sudo install -m 0644 reeve-bluetooth-host.apparmor /etc/apparmor.d/reeve-bluetooth-host
   sudo apparmor_parser -r -W /etc/apparmor.d/reeve-bluetooth-host
   ```

   Repeat the check from step 5 with `--security-opt apparmor=reeve-bluetooth-host` after `--rm`; it now lists
   `/org/bluez/hci0`. Then set the instance parameter `security.appArmorProfile` to `reeve-bluetooth-host` when you
   install or edit the plugin. This needs a Reeve built on Reeve.Workloads 1.5.0 or later. A node that has not
   loaded the profile does not start the adapter.

The system bus socket must be `system_bus_socket` in the directory the `dbusHostPath` parameter names, by default
`/var/run/dbus` (a link to `/run/dbus` on most distributions). Reeve mounts that directory read-only into the
container.

With Docker, nothing else is needed: Reeve starts the container as `65532:65532` with every capability dropped,
`no-new-privileges`, the volume handed to group 65532 and the bus directory mounted read-only. To hand the volume
to the group, Reeve's Docker provider runs a short-lived helper from `docker.io/library/busybox` (pinned by
digest), so a node that pulls through a mirror needs that image mirrored too. With Kubernetes,
the pod runs with `runAsNonRoot` (the image's user is 65532), `allowPrivilegeEscalation: false`, every
capability dropped, `fsGroup: 65532` and a read-only `hostPath` volume for the bus directory. With
`security.appArmorProfile` set, the container runs under that node profile (Kubernetes 1.30 or later). Do not
enable user namespaces for the adapter (`security.userNamespace`): the host's bus would then see another uid.

`bluetoothd` belongs to the host now. Keep the bundled variant off that radio, and let the host power the radio
and keep it unblocked: BlueZ's `AutoEnable=true` (the default in `/etc/bluetooth/main.conf`) powers it when
`bluetoothd` starts, or run `bluetoothctl power on`. The adapter may not power it itself; on a radio that is off it
reports `Degraded` with `AccessDenied` until the host powers it.

Moving a bindkey volume from the host BlueZ variant back to the bundled one needs a hand: the host variant leaves
the store owned by uid 65532 and readable by it only, which the bundled variant's root, holding no capability that
overrides file permissions, cannot read, and cannot `chown` either. Give the files back to root from outside the
adapter, with a step that may change owners: on the Docker host, for example
`docker run --rm --user 0 -v <volume>:/data busybox chown 0:0 /data/bindkeys.dat /data/bindkeys.dat.key`; on
Kubernetes, a one-off root pod with `CHOWN` that mounts the claim. Or remove the files and let the plugin hand the
keys to the adapter again.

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
| `ForgetAfterHours` | `24` | Hours of silence before a tracked device, already reported offline, is forgotten and leaves the reconnect snapshot. |
| `MaxTrackedDevices` | `512` | Most devices held at once. The offline device heard longest ago makes room for a new one; while every tracked device is still heard, every other one is ignored and the adapter logs a warning (see the [FAQ](../faq.md#the-adapter-logs-that-it-ignores-devices)). The limit bounds the snapshot sent on every reconnect. The adapter watches at most 400 devices at once and the plugin holds at most 2048, so a much higher value gains little. |
| `RawAdvertisementLogging` | `false` | Log each device announcement and each device going offline. |
| `BleDiscoveryEnabled` | `true` | Publish discovery candidates for devices with a stable address. |
| `BindkeyStorePath` | `/var/lib/reeve-bluetooth/bindkeys.dat` | Encrypted bindkey store. The master key is written beside it as `<path>.key`, so the path must be on a persistent volume. The list of announced devices is written to `devices.json` in the same directory. |

### Supported devices

- Xiaomi MiBeacon sensors that advertise temperature, humidity, illuminance or battery, for example LYWSD03MMC,
  LYWSD02, MJWSD05MMC and HHCCJCY01 (Flower Care). Decoding goes by the reading, not by the model. The adapter
  also decodes soil moisture, conductivity and smoke, but the plugin does not turn them into device features, so
  they do not appear in Reeve.
- BTHome v2, unencrypted advertisements: temperature, humidity and battery. An encrypted BTHome advertisement is
  not decoded, even with a bindkey.
- SwitchBot sensors, which need no key:

  | Device | Readings |
  |---|---|
  | Meter, Meter Plus, Indoor/Outdoor Thermo-Hygrometer, Meter Pro | temperature, humidity, battery |
  | Meter Pro CO2 | temperature, humidity, battery, carbon dioxide |
  | Hub 2 | temperature, humidity, illuminance |
  | Motion Sensor | motion, battery |
  | Contact Sensor | contact (open, or left open past its timeout), motion, battery |
  | Water Leak Detector | leak, tamper, battery, battery low |

  A SwitchBot device names its model only in its scan response, so it appears once the radio has received one;
  BlueZ's discovery asks for scan responses. The light level a motion or contact sensor reports (bright or dark),
  the contact sensor's button counter and the meters' display unit are not turned into device features. Bots,
  curtains, blinds, plugs, bulbs, locks, humidifiers and the other SwitchBot devices that are operated over a
  connection are not reported at all, because the adapter opens no connections.

- iBeacon tags, as a sensor that reports presence. The device's `presenceDetected` is true while the tag is heard.
  When it has been silent for `OfflineTimeoutMinutes`, the device reports `presenceDetected` false and stays
  available. The proximity UUID, major, minor, the measured power and an estimated distance in metres are vendor
  properties of the device (`ibeacon_uuid`, `ibeacon_major`, `ibeacon_minor`, `measured_power`, `distance`). The
  distance is estimated from the measured power and the signal strength, is rough, and is refreshed once a minute, as
  are the other properties when the tag changes them.

  A sensor that also sends iBeacon frames reports presence too, and then never goes offline: when it falls silent it
  stays online with `presenceDetected` false and its last readings, so an old temperature looks current. Check
  `presenceDetected` before relying on the readings of such a sensor.

  Presence means that the adapter heard the tag, so every tag turns absent when the radio has not worked for
  `OfflineTimeoutMinutes`; the plugin is `Degraded` then. While the adapter is not running or has no session with Reeve,
  presence keeps its last value. After a restart the timeout starts again, so a tag that left in the meantime turns
  absent `OfflineTimeoutMinutes` after the adapter's start, without its other properties and readings, which are not
  saved. See [the FAQ](../faq.md#a-tag-that-is-gone-stays-present-or-a-sensor-that-is-gone-stays-online) for the
  cases in which it does not.

  A tag is identified by its Bluetooth address, so only tags with a public or static address are reported; a
  beacon that rotates its address would become a new device every few minutes. Two tags that send the same UUID,
  major and minor from different addresses are two devices. Every such beacon in range is reported, named or
  not, including a neighbour's. Tilt hydrometers, which send measurements in place of major and minor, are not
  reported.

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
the encrypted sensors stay undecoded until the plugin has handed the keys back. The files belong to root in the
bundled variant and to uid 65532 in the host BlueZ variant. A store that root wrote is handed over to uid 65532
when it is first used by the host variant: Reeve gives the volume to group 65532, and the adapter rewrites both
files as its own, readable by itself only.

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

Install a version whose `minSdkVersion` your Reeve satisfies. The bindkey volume carries over; do not delete
it.

## Backup

The volume also holds `devices.json`, the list of devices the adapter has announced, with their Bluetooth addresses. It
needs no backup.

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
