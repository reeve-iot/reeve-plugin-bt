# Architecture

## Purpose

The integration reads passive BLE sensor advertisements (Xiaomi MiBeacon and BTHome v2) and turns them into
Reeve devices. It controls nothing: a device command sent to a Bluetooth device fails instead of reporting
success.

The Reeve backend has no radio and may run as several replicas, so the integration is split into two parts that
never share a process: a plugin inside the backend and an adapter next to the radio. Both depend only on the
published Reeve SDK packages.

```mermaid
graph LR
    subgraph Host with BLE radio
        BlueZ["bundled BlueZ<br/>(private D-Bus)"] <--> Adapter["Adapter<br/>(Reeve.Adapters.Bluetooth)"]
    end
    Adapter <-->|session: discovery, state, health, commands| Gateway["Workload gateway<br/>(Reeve backend)"]
    Gateway --> Sink["Session sink<br/>devices and candidates"]
    Plugin["Plugin<br/>(Reeve.Plugins.Bluetooth, in-process)"] -->|configure command| Gateway
    Gateway -->|adapter frames| Plugin
```

The adapter's only connection is its gateway session. The plugin learns about devices only from the adapter's
frames, which Reeve hands to it, and keeps its state in Reeve's plugin storage.

## Building blocks

| Part | Kind | Responsibility |
|---|---|---|
| `Reeve.Adapters.Bluetooth` | container image | Runs where the radio is. Drives its own BlueZ over D-Bus, tracks advertisements, decodes MiBeacon and BTHome, stores bindkeys, and talks to the gateway. Sends discovery, device state and health frames, and answers `configure` commands. |
| `Reeve.Plugins.Bluetooth` | in-process plugin (OCI artifact) | Holds no D-Bus or BlueZ code. Turns the adapter's frames into devices, stores bindkeys through Reeve's object storage and sends them to the adapter. |
| `deploy/usbip-attach-host.sh` | host script | Attaches a USB/IP-exported dongle on the adapter's host. |

## The adapter

### Container

The adapter is a `single-node` workload with host networking, because the kernel's Bluetooth HCI socket belongs
to the host's network namespace. Its entrypoint starts a private `dbus-daemon` and the bundled `bluetoothd`,
unblocks rfkill and raises the HCI link, then starts the adapter process. The bus exists only inside the
container. Its policy is permissive because `bluetoothd` and the adapter are its only peers and both run as
root. `bluetoothd` opens privileged L2CAP channels (ATT and SDP), which is why the container needs
`NET_BIND_SERVICE`.

The entrypoint restarts `bluetoothd` whenever it exits. The delay starts at two seconds, doubles up to a minute
while it keeps exiting, and starts again from two seconds after a run that lasted a minute.

The gateway settings (`REEVE_GATEWAY_URL`, `REEVE_WORKLOAD_TOKEN`, `REEVE_SPEC_HASH`, `REEVE_INSTANCE_ID`) come
from the environment Reeve gives the workload. A missing or malformed gateway URL stops the adapter at start. A
URL that parses but does not answer is retried with backoff and logged as a failed connect.

### Keeping discovery running

The adapter keeps BLE discovery running for as long as it runs. A failed start (no adapter yet, `bluetoothd` not
on the bus, the radio blocked) is retried after one second, doubling up to thirty seconds.

While discovery runs, three BlueZ signals mean the scan was lost: the adapter's `Powered` property turns false,
the `org.bluez.Adapter1` interface of the scanning adapter is removed (a USB reset or a detached USB/IP dongle),
or `org.bluez` loses its owner on the bus (`bluetoothd` exited). The adapter then drops its watches on that radio
and starts discovery again, looking the radio up afresh, so a dongle that comes back under another `hciN` is
found when `AdapterName` is `auto`. `Discovering` turning false is not a loss: BlueZ restarts discovery itself
while the discovery client stays registered on a powered radio.

The adapter's health is `Online` only while discovery runs. Otherwise it is `Degraded`, with the reason as its
last error (`BLE discovery is starting` until the first start returns). A health frame goes out on every change
and on the health interval.

Reeve does not pass adapter health frames to plugins, so the adapter also sends its radio state as a data frame of
kind `bluetooth.radio-health` (`instanceId`, `status` `online` or `degraded`, `lastError`, `timestamp`). It is sent
on every change, on the health interval, and after the snapshot of every connection. The plugin keeps the newest
report per adapter instance and reports `Degraded`, with the adapter's last error, while any instance's radio is
not `online`. The periodic resend lets a replica that starts later catch up within one interval.

A report stays until the same instance sends a newer one. An adapter instance that is removed while degraded
keeps the plugin `Degraded` until the plugin instance reloads or the backend restarts. Reports are ordered by the
adapter's clock, so the nodes' clocks should be synchronised.

After every reconnect the adapter sends its full current state: every known device's discovery and latest
readings, read at that moment, never replayed from a buffer. An unsupported command gets an unsuccessful answer
instead of an exception, so the caller's wait ends.

### Tracking advertisements

- BlueZ reports only the first advertisement of a device as `DeviceFound`. Later ones arrive as `Device1`
  `PropertiesChanged` signals, and only with `DuplicateData=true` on the discovery filter. The tracker therefore
  watches every tracked device for property changes.
- Each watch is one D-Bus match rule, and `dbus-daemon` refuses a connection's 513th. The tracker keeps at most
  400 watches and evicts the least recently heard device to make room. A paired, trusted or connected device is
  never evicted, because BlueZ keeps those objects and the device would never be found again.
- Removed devices are read from `InterfacesRemoved` on BlueZ's object manager.
- A device silent for 10 minutes is dropped from the tracker and from BlueZ, and BlueZ announces it afresh when it
  is heard again. The device table forgets a device silent for `ForgetAfterHours` (default 24), so a gone device
  leaves nothing in the reconnect snapshot.
- The device table holds at most `MaxTrackedDevices` devices. The gateway closes a session whose frame exceeds
  1 MiB, so an unbounded snapshot would keep the adapter reconnecting. Reeve removes nothing when a device leaves
  the snapshot.
- Times are monotonic, so a clock step on a board without a real-time clock does not forget every device at once.
- Most advertisements repeat the last reading with only a new RSSI or frame counter. Every advertisement counts as
  hearing the device, but a state frame goes out only when a reading changed, the device was announced, or 60 s
  passed since the last frame.
- Sensors that send one reading per advertisement (temperature, then humidity, then battery) are merged: the
  adapter keeps the latest value per reading and announces the device again whenever it learns a new one.

### Devices that are not reported

A passive scan sees every nearby phone, wearable and beacon. The adapter tracks a device only once one of its
advertisements decodes to a reading, or is an encrypted MiBeacon frame it could not decrypt yet. Everything else
produces no device and no state frames; a device with a stable address still produces a discovery candidate (see
[Wire contracts](#wire-contracts)). Encrypted sensors must stay tracked: their state frames carry the adapter key
the bindkey is sealed to, and they are how the sensor reaches the bindkey picker.

No discovery candidate is published for resolvable or non-resolvable private addresses: they change every few
minutes and the adapter, which holds no bonding keys, cannot resolve them. An address of unknown type counts as
stable, and a random address counts as static only when its two top bits are set.

## Wire contracts

Two reserved keys carry what the plugin cannot get any other way. Both are declared in the adapter and in the
plugin and must change together.

| Key | Frame | Purpose |
|---|---|---|
| `__adapterPubKey` | every device state frame except the offline report | The adapter's public key, which the plugin seals bindkeys to. The key changes with every adapter process, so every frame carries the current one. A public key is not secret. |
| `__bleDiscovery` | every discovery frame | The raw decoder result: capabilities, the reading keys the device sends, and advertisement details that the typed `Vendor`, `Model` and `Capabilities` fields cannot carry. |

A discovery frame without `__bleDiscovery` does not classify the device; the device is classified once one of its
state frames decodes to a reading.

The other literals both sides share are the `configure` payload fields `externalId` and `bindkeyCiphertext`, the
`online` state key and the `bluetooth.radio-health` data kind with its fields. The `ble-adapter` workload id is
shared by the plugin and the manifest.

Every device with a public or static address gets a discovery candidate with the capability `ble-candidate`,
which Reeve routes on. Candidates are keyed on a hashed identifier: `SHA-256(MAC)` of the upper-cased MAC, first
16 bytes, unpadded URL-safe base64, so the candidate's id and address field never carry the raw MAC. Decoded
sensors use their MAC as the device id on discovery and state frames.

The plugin observes one private data kind, `bluetooth.radio-health`, described above.

## Commands

The only command is `configure`, which sets or removes one device's bindkey. The plugin sends it to the
`ble-adapter` workload, and Reeve delivers it to every online adapter instance, so the result reports how many
instances it reached, not what each did. The adapter answers a payload with a missing or mistyped field with
`invalid_payload`, a payload it cannot read or a ciphertext it cannot open with `handler_error`, and any other
command with `unsupported_command`.

## The plugin

### Turning frames into devices

The plugin announces a device only once it knows what the device is. A state frame that decodes to sensor
readings classifies the device by itself, because the adapter's discovery frame can be missed after a restart.
State for a device that is not classified yet is not passed on, since Reeve keeps state only for devices it
knows.

A state entry with `online:false` (the adapter's sweep of a silent sensor) becomes an availability report of
false with no readings, so Reeve's offline mark stays. A new announcement never removes a reading the device
announced before, because Reeve drops a capability that an announcement leaves out, and a sensor's first frame
after a restart carries only one reading. An observed frame the plugin cannot read throws, so Reeve records a
gap; on the replica that holds the session, an unreadable radio-health frame is dropped with a warning.

### Bindkeys

Encrypted sensors need a per-device AES bindkey. The plugin stores the key first, under the object storage key
`bindkey/{deviceId}` marked sensitive so Reeve encrypts it, then seals it to the adapter's public key and sends a
`configure` command. The newest frame's adapter key is used, because an older one may belong to an adapter
process that no longer exists.

The stored key is the source of truth. The plugin remembers in memory which device and adapter key pairs it has
delivered. When a device shows up under an adapter key it has not delivered to, the plugin reads the stored key,
seals it and sends it. A successful send records the pair and a failed one does not, so a later frame retries.
Concurrent frames of one device send once. Because the adapter key changes with every adapter process, a
restarted adapter, even one that lost its store, gets every stored key back as its devices are heard.

The set action reports success when the key was sent; the adapter's answer is not awaited. It reports an error
when no adapter was online, the adapter key is not yet known, or the send failed or was partial. After a failed
send or an unknown adapter key, the stored key goes out with the device's next frame on the replica that holds
the session; a partial send, or an action run on another replica, needs the action run again.

Removal sends a null ciphertext and deletes the stored key, so no later delivery brings it back. The adapter
takes a null ciphertext as "delete this device's key", stops decoding the device and drops the readings it
decrypted with that key. The remove action reports success only when the removal was sent to every online
adapter.

Object storage keys must match `^[A-Za-z0-9._/\-]+$`, so other characters, such as the colons of a MAC, become
`_` in the storage key. The device id sent to the adapter is not changed.

The adapter's `FileBindkeyStore` encrypts each key with AES-GCM under a random 256-bit master key kept in a
sibling `<path>.key` file (mode 0600). The store is replaced by writing a new file and renaming it over the old
one, so an interrupted write cannot corrupt it.

### Several backend replicas

With several replicas, one holds the adapter's session and the others observe its frames. An observing replica
learns from each frame (the adapter key, the device's classification) but performs no effect: it announces no
device, writes no storage and sends no command.

The plugin observes the `Discovered`, `State` and `Snapshot` telemetry streams and the `bluetooth.radio-health`
data kind. Its checkpoint holds the device registry and the adapter keys; it contains no secret, and bindkeys
never travel in it. When Reeve reports a gap, the plugin marks its checkpoints incomplete until it receives a
complete one. An older or repeated frame never makes an adapter look offline, and an unclassified rediscovery
never removes a device's type. Bindkey delivery happens only on the replica that holds the session.

Two limits apply. The replica that holds the session is never handed a checkpoint, so after a gap there its
checkpoints stay incomplete until the plugin instance reloads. Checkpoints cover every adapter instance the
plugin serves, so with two adapter instances, restoring a checkpoint taken from one instance clears what was
learned from the other.

## Rules

- The plugin never uses D-Bus or BlueZ. The adapter's only connection outside its container is its gateway
  session.
- The adapter runs JIT-compiled and untrimmed. Its D-Bus library builds proxies with `Reflection.Emit`, which
  the trim and AOT analyzers cannot see.
- A bindkey is never sent unencrypted, never logged and never stored in a checkpoint.
- The bindkey actions are plugin instance actions, so Reeve checks `integrations.manage` before running them. The
  plugin maps no HTTP routes.
- MAC addresses are personal data. The adapter logs them only at `Debug` level, and discovery candidates carry
  them hashed.
- A gone device leaves nothing in the reconnect snapshot, and the snapshot stays under the gateway's frame limit.
- The wire literals above are declared on both sides and change together.
