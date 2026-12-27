# Architecture

## Purpose

The integration reads passive BLE sensor advertisements (Xiaomi MiBeacon, BTHome v2 and SwitchBot) and iBeacon tags and turns them into
Reeve devices. It controls nothing: a device command sent to a Bluetooth device fails instead of reporting
success.

The Reeve backend has no radio and may run as several replicas, so the integration is split into two parts that
never share a process: a plugin inside the backend and an adapter next to the radio. Both depend only on the
published Reeve SDK packages.

```mermaid
graph LR
    subgraph Host with BLE radio
        BlueZ["bundled BlueZ (private D-Bus)<br/>or the host's BlueZ (host D-Bus)"] <--> Adapter["Adapter<br/>(Reeve.Adapters.Bluetooth)"]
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
| `Reeve.Adapters.Bluetooth` | container image | Runs where the radio is. Drives its own BlueZ, or the host's, over D-Bus, tracks advertisements, decodes MiBeacon, BTHome, SwitchBot sensors and iBeacon, stores bindkeys, and talks to the gateway. Sends discovery, device state and health frames, and answers `configure` commands. |
| `Reeve.Plugins.Bluetooth` | in-process plugin (OCI artifact) | Holds no D-Bus or BlueZ code. Turns the adapter's frames into devices, stores bindkeys through Reeve's object storage and sends them to the adapter. |
| `deploy/usbip-attach-host.sh` | host script | Attaches a USB/IP-exported dongle on the adapter's host. |
| `deploy/host-bluez/reeve-bluetooth.conf` | host D-Bus policy | Lets the host variant's adapter (uid 65532) call the host's `org.bluez`. |

## The adapter

### Container

The adapter is a `single-node` workload. It ships in two variants of the plugin manifest, which share the plugin,
the image, the workload id and every setting, and differ only in where BlueZ comes from and so in the privileges
the workload declares:

| Variant | Manifest | BlueZ | Container |
|---|---|---|---|
| Bundled (default) | `reeve-plugin.json` | a private `dbus-daemon` and the bundled `bluetoothd` inside the container | starts as root, host networking, `NET_ADMIN`, `NET_RAW`, `NET_BIND_SERVICE` |
| Host BlueZ | `reeve-plugin.host.json` | the host's `bluetoothd`, over the host's system bus mounted read-only at `/var/run/dbus` | uid 65532, no capabilities, no host networking |

The entrypoint reads the variant from `REEVE_BT_BLUEZ_SOURCE` (`bundled` or `host`), which each manifest sets as
a literal. In the bundled variant the bundled `bluetoothd` needs host networking, because the kernel's Bluetooth
sockets exist only in the host's network namespace. The entrypoint starts the private `dbus-daemon` and the
bundled `bluetoothd`, unblocks rfkill and raises the HCI link, then becomes the adapter process (PID 1). The bus
exists only inside the container. In the host variant the entrypoint starts neither and becomes the adapter at
once.

The adapter is a Native AOT binary, `/app/Reeve.Adapters.Bluetooth`, built for the image's architecture. The image
is based on `runtime-deps` and carries no .NET runtime; `libsodium.so` sits next to the binary. The .NET diagnostic
tools (`dotnet-counters`, `dotnet-trace`, `dotnet-dump`) do not attach to it.

The adapter talks to BlueZ through `Tmds.DBus.Protocol`. The proxies for `org.freedesktop.DBus.ObjectManager`,
`org.bluez.Adapter1` and `org.bluez.Device1` are generated at build time by `Tmds.DBus.Generator` from
`src/Reeve.Adapters.Bluetooth/BlueZ/bluez.xml`, which lists only the members the adapter uses. Each discovery
session opens its own D-Bus connection and closes it when the session ends, which also releases its discovery
client in BlueZ.

### Privileges

Reeve starts a workload with every capability dropped except those its manifest declares, with `no_new_privs`
set (Docker `no-new-privileges`, Kubernetes `allowPrivilegeEscalation: false`), and as root only when it declares
`runAsRoot`. A manifest may declare only `NET_ADMIN`, `NET_RAW`, `NET_BIND_SERVICE` and `SYS_ADMIN`, so a container
that starts as root cannot change user: that needs `SETUID` and `SETGID`. File capabilities and setuid binaries do
not help either, because `no_new_privs` ignores them.

In the bundled variant the entrypoint therefore narrows capabilities per process instead of changing user. It
runs each process through `setpriv --no-new-privs` and `capsh --caps=...`, which leave the process exactly the
capabilities it needs as permitted and effective set, and none inheritable or ambient:

| Process | User | Capabilities |
|---|---|---|
| `bluetoothd` and the loop that restarts it | uid 0 | `NET_ADMIN`, `NET_RAW`, `NET_BIND_SERVICE` |
| `dbus-daemon` (private bus) | uid 0 | none |
| the .NET adapter (PID 1) | uid 0 | none |

With `no_new_privs` set, a process whose permitted set was emptied gets nothing back when it executes another
program, not even as root: the kernel caps the new program's capabilities at the old permitted set. The bounding
set stays the container's (`CapBnd` 0x3400), because dropping it needs `CAP_SETPCAP`, which a manifest cannot
declare; it gives nothing to a process with an empty permitted set under `no_new_privs`. The adapter, which parses
untrusted radio input and talks to the network, so holds no capability at all.

Capabilities alone do not separate the adapter from `bluetoothd`, though: both run as uid 0, and uid 0 may write
every file root owns, which is nearly all of the container's root filesystem, and rename the directories in `/`.
A compromised adapter could replace a program or library that `bluetoothd`'s restart loop runs, or that the
entrypoint runs when Docker restarts the container, and kill `bluetoothd`; the replacement would then run with
`bluetoothd`'s capabilities. Re-owning the image's files does not help, because the container's `/` belongs to
root whatever the image says. So the entrypoint also confines the adapter and `dbus-daemon` with Landlock
(`setpriv --landlock-*`), which needs no privilege under `no_new_privs`: they may read and execute anywhere, but
write only below the directories they need, and nowhere else, whoever owns the files:

| Process | May write below |
|---|---|
| the .NET adapter | the bindkey store's directory (`/data`), `/tmp`, and `/dev/null` |
| `dbus-daemon` | `/run/reeve-dbus` (its socket), and `/dev/null` |

Landlock needs Linux 5.13 or later with `landlock` among its security modules (`/sys/kernel/security/lsm`; most
distribution kernels have it), and a seccomp profile that lets the `landlock_*` system calls through (Docker's
default profile does; with Kubernetes it depends on the runtime's `RuntimeDefault` profile).
The entrypoint takes the widest set of rights the kernel offers (`refer` from 5.19, `truncate` from 6.2). Where
Landlock is missing, it logs a warning and starts the processes without it; capabilities are then narrowed as
above, but a compromised adapter could reach `bluetoothd`'s capabilities through the filesystem. The adapter's log
states which applies (`Landlock on` or `off`).

What Landlock leaves to a compromised adapter: it can still kill `bluetoothd` and `dbus-daemon` (the same uid), and
it is `bluetoothd`'s client on the private bus, as it has to be. It can no longer write `bluetoothd`'s state in
`/var/lib/bluetooth`, nor anything under `/usr`, `/etc` or `/run`.

`bluetoothd` needs `NET_ADMIN` for the kernel's Bluetooth management socket and `NET_BIND_SERVICE` for the L2CAP
PSMs below 0x1001 it listens on: SDP on PSM 1 and ATT over BR/EDR on PSM 31. Without `NET_BIND_SERVICE` it cannot
create the GATT database of a dual-mode controller and does not register the controller, whatever
`ControllerMode` says, because it reads the controller's BR/EDR setting before its own request to turn BR/EDR off
has completed. BlueZ's own systemd unit keeps the same two (`CapabilityBoundingSet=CAP_NET_ADMIN
CAP_NET_BIND_SERVICE`). `NET_RAW` is kept for raw HCI access; BlueZ 5.85's `bluetoothd` opens no raw HCI socket,
so it is a candidate for removal once a hardware test shows the bundled stack works without it. `bluetoothd`
runs without `--experimental`: that flag enables experimental D-Bus interfaces (advertisement monitors,
`ConnectDevice`, `PreferredBearer`) and experimental drivers and plugins (LE Audio's BAP, BASS, VCP, CSIP and MCP,
ASHA, the admin plugin), none of which scanning uses.

The private bus admits uid 0 only, lets it own `org.bluez` and no other name, and lets it call `org.bluez` and the
bus itself. The entrypoint refuses to start the bundled stack when a host system bus is mounted at `/run/dbus`
(uid 0 on the host's bus is root on the host), when the container does not start as root, and when `setpriv` or
`capsh` is missing.

In the host variant the whole container runs as uid 65532 (`reeve`, the image's `USER`) with no capabilities and
an empty bounding set. Kubernetes runs it with `runAsNonRoot` and the image's numeric user; Docker with
`--user 65532:65532`. The bindkey volume is handed to group 65532 (`privileges.fsGroup`). The host's D-Bus policy
decides what uid 65532 may do on the host's bus. BlueZ's own policy lets every local user call `org.bluez`, so
`deploy/host-bluez/reeve-bluetooth.conf` first denies uid 65532 everything on `org.bluez`, then allows only what
scanning needs: `ObjectManager.GetManagedObjects`, `Properties.Get` and `GetAll`, `Introspect`, and
`Adapter1.SetDiscoveryFilter`, `GetDiscoveryFilters`, `StartDiscovery` and `StopDiscovery`. It cannot set a
property (so it cannot power the radio: the host does), pair, connect, remove a device, or register an agent or a
profile. The adapter sets `Powered` only on a radio that is off. A refused `RemoveDevice` is a failed removal, so
the adapter keeps watching the device; its object stays on the host until the host's `bluetoothd` drops it, which
it does for a device nobody paired once it has been silent for `TemporaryTimeout` (30 s by default). The entrypoint confines the adapter with Landlock here
too, and refuses the host variant as root, because uid 0 on the host's bus is root on the host.

A single manifest cannot offer both variants behind a parameter: Reeve fixes a workload's privileges in its
manifest, deploys every workload a manifest declares for each plugin instance, and lets a parameter narrow only
the network mode. Hence two plugins built from the same code: `bluetooth` (`reeve-plugin.json`) and
`bluetooth-host` (`reeve-plugin.host.json`). The build property `BluetoothBlueZ` (`bundled` or `host`) picks the
plugin type the factory declares; Reeve refuses a manifest whose `pluginTypeId` differs from the factory's, which
CI and the Release workflow check with `reeve-plugindev validate`. `tests/manifest/test_manifests.py` checks that
the two manifests differ in nothing else the plugin depends on. Reeve keeps a plugin's storage under its type, so
the two plugins do not share bindkeys.

The entrypoint restarts `bluetoothd` whenever it exits. The delay starts at two seconds, doubles up to a minute
while it keeps exiting, and starts again from two seconds after a run that lasted a minute.

The gateway settings (`REEVE_GATEWAY_URL`, `REEVE_WORKLOAD_TOKEN`, `REEVE_SPEC_HASH`, `REEVE_INSTANCE_ID`) come
from the environment Reeve gives the workload. A missing or malformed gateway URL stops the adapter at start. A
URL that parses but does not answer is retried with backoff and logged as a failed connect.

### Keeping discovery running

The adapter keeps BLE discovery running for as long as it runs. A failed start (no adapter yet, `bluetoothd` not
on the bus, the radio blocked) is retried after one second, doubling up to thirty seconds.

While discovery runs, four events mean the scan was lost: the adapter's `Powered` property turns false, the
`org.bluez.Adapter1` interface of the scanning adapter is removed (a USB reset or a detached USB/IP dongle),
`org.bluez` loses its owner on the bus (`bluetoothd` exited), or the D-Bus connection drops. The adapter then drops
its watches on that radio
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
  watches every tracked device for property changes. Only a property that carries a new value counts as a change:
  BlueZ invalidates `RSSI` on every device when discovery stops or the radio powers off, and an invalidation never
  re-emits an advertisement.
- Each watch is one D-Bus match rule, and `dbus-daemon` refuses a connection's 513th. The tracker keeps at most
  400 watches and evicts the least recently heard device to make room. A paired, trusted or connected device is
  never evicted, because BlueZ keeps those objects and the device would never be found again.
- Removed devices are read from `InterfacesRemoved` on BlueZ's object manager.
- A device silent for 10 minutes is dropped from the tracker and from BlueZ, and BlueZ announces it afresh when it
  is heard again. The device table forgets a device silent for `ForgetAfterHours` (default 24), so a gone device
  leaves nothing in the reconnect snapshot.
- The device table holds at most `MaxTrackedDevices` devices, which bounds the snapshot. A new device takes the place
  of the offline one heard longest ago. When every tracked device is still being heard, the new one is ignored and
  the adapter logs a warning. The table remembers nothing about a device that made room, so one that comes back to a
  full table is ignored like any other and stays offline, or absent, in Reeve until there is room.
- Reeve removes nothing when a device leaves the table, so a device that left it unreported would keep its last state
  for ever. A device therefore leaves the table only after it was reported offline, and only while a gateway session
  is up: without one it stays, and the next snapshot carries its offline state.
- The announced devices are saved as `devices.json` beside the bindkey store, at most every 15 seconds and when the
  adapter stops. A device that is being heard is saved without its readings, so that an old one is never reported as
  fresh. For a silent device the report of its silence is saved, which for an iBeacon holds its last readings. A restarted adapter loads them, counts their silence from its own start, and
  so reports the ones that never come back. A list it cannot read or use is logged and starts empty.
- Times are monotonic, so a clock step on a board without a real-time clock does not forget every device at once.
- Most advertisements repeat the last reading with only a new RSSI or frame counter. Every advertisement counts as
  hearing the device, but a state frame goes out only when a reading changed, the device was announced, or 60 s
  passed since the last frame.
- An iBeacon's distance estimate follows the signal strength of every frame, and some beacons put changing data in
  major and minor. So a new distance, UUID, major, minor or measured power is by itself not a changed reading: it goes
  out with the next frame that is sent for another reason, at the latest after 60 s.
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

### SwitchBot sensors

A SwitchBot device puts its device type in the first byte of its service data (UUID `0xFD3D`, or `0x0D00` on old
firmware), which it sends in the scan response, and most of its readings in manufacturer data (company
`0x0969`), which it sends in the advertisement. BlueZ's discovery scans actively and keeps both on the device
object, so each sighting the adapter reads carries the two together. The decoder claims an advertisement only
when the service data names a sensor it knows: the meters, the Hub 2, and the motion, contact and water leak
sensors. An advertisement without service data is not decoded, because nothing else in it names the model.

A meter that has not measured yet sends zero for both temperature and humidity; that frame yields no reading. A
carbon dioxide value above 9999 ppm, the sensor's range, is left out. A contact sensor left open past its timeout
is reported as open. The Hub 2 sends a light level from 1 to 21, which the decoder turns into lux with the table
SwitchBot gave the PySwitchbot project.

SwitchBot devices that are operated over a GATT connection (bots, curtains, blinds, plugs, bulbs, locks,
humidifiers) are not claimed, so they produce no device. Reporting their state without being able to command
them would show a switch or a cover that does nothing.

### iBeacon tags

An iBeacon frame is Apple manufacturer data (company `0x004C`) that starts with `0x02 0x15`, followed by a
16-byte proximity UUID, a major and a minor (big-endian) and the signal strength the beacon measures at one
metre. The decoder reports those, `presence` true, and a distance estimated from the measured power and the RSSI
of the frame, in whole metres and capped at 400 m. A frame with a measured power or an RSSI of zero gives no
distance. The decoder runs after the sensor decoders. A sensor that also sends iBeacon frames is one device with the
capabilities of both, and it keeps the vendor, product and name its sensor frames gave it.

The device id is the Bluetooth address, as for every other device. The adapter therefore tracks a beacon only
when its address is public or static, the same test the discovery candidates use; a beacon on a rotating address
is not tracked, because each new address would be a new device. Tilt hydrometers, which send temperature and
gravity as major and minor, are not claimed.

The plugin announces a beacon as a sensor with `presenceDetected` and five vendor properties. When a device with the
beacon capability has been silent for the offline timeout, the adapter sends an ordinary state with `presence` false,
its last readings and no distance, instead of `online` false. The device stays available in Reeve, because a state
implies that it is, and an automation can act on the tag leaving. A sensor that also sends iBeacon frames is treated
the same way, so its silence shows as absence and not as offline: it stays online with its last readings.

## Wire contracts

Two reserved keys carry what the plugin cannot get any other way. Both are declared in the adapter and in the
plugin and must change together.

| Key | Frame | Purpose |
|---|---|---|
| `__adapterPubKey` | every device state frame except the report of a silent device | The adapter's public key, which the plugin seals bindkeys to. The key changes with every adapter process, so every frame carries the current one. A public key is not secret. An adapter built against SDK 1.9 sends an X-Wing key (ML-KEM-768 with X25519) of 2432 hex characters and the plugin's sealed bindkey is 2360; an adapter built against SDK 1.8 or earlier, still running during an upgrade or under the Manual provider, sends a 64-character X25519 key and the plugin still seals to it (184 characters). |
| `__bleDiscovery` | every discovery frame | The raw decoder result: capabilities, the reading keys the device sends, and advertisement details that the typed `Vendor`, `Model` and `Capabilities` fields cannot carry. |

A discovery frame without `__bleDiscovery` does not classify the device; the device is classified once one of its
state frames decodes to a reading.

The other literals both sides share are the `configure` payload fields `externalId` and `bindkeyCiphertext`, the
`online` and `presence` state keys, the `IBeacon` capability and the `bluetooth.radio-health` data kind with its
fields. The `ble-adapter` workload id is shared by the plugin and the manifest.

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
false with no readings, so Reeve's offline mark stays: a state implies online, so the two are never sent together. A
silent iBeacon arrives as a state with `presence:false` and is passed on like any other state. A new announcement never removes a reading the device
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

A file the adapter cannot narrow to mode 0600 because it does not own it (a store written by root under an
earlier version, which the host variant's `fsGroup` hands to group 65532 as 0660) is rewritten the same way, so it
becomes the adapter's own. A store the adapter cannot read fails the start instead of loading empty, because the
next save would replace every key in it; a corrupt store still loads empty.

### Several backend replicas

With several replicas, one holds the adapter's session and the others observe its frames. An observing replica
learns from each frame (the adapter key, the device's classification) but performs no effect: it announces no
device, writes no storage and sends no command.

The plugin observes the `Discovered`, `State` and `Snapshot` telemetry streams and the `bluetooth.radio-health`
data kind. Its checkpoint holds the device registry and the adapter keys; it contains no secret, and bindkeys
never travel in it. The checkpoint keeps one adapter key per device, so with X-Wing keys an entry grows from about 0.1 KB to about 2.5 KB, which is about 5 MB at the 2048 tracked devices the plugin keeps, and every state frame grows by about 2.4 KB, so the observation history holds fewer frames within the host's per-stream budget. When Reeve reports a gap, the plugin marks its checkpoints incomplete until it receives a
complete one. An older or repeated frame never makes an adapter look offline, and an unclassified rediscovery
never removes a device's type. Bindkey delivery happens only on the replica that holds the session.

Two limits apply. The replica that holds the session is never handed a checkpoint, so after a gap there its
checkpoints stay incomplete until the plugin instance reloads. Checkpoints cover every adapter instance the
plugin serves, so with two adapter instances, restoring a checkpoint taken from one instance clears what was
learned from the other.

## Rules

- The plugin never uses D-Bus or BlueZ. The adapter's only connections outside its container are its gateway
  session and, in the host variant, the host's system bus.
- No process of the adapter holds a capability it does not need, and none runs without `no_new_privs`. The
  adapter itself holds none, and where the kernel offers Landlock it writes only below its bindkey store and
  `/tmp`. The host variant never runs as root. `tests/container/test-adapter-image.sh` checks every process of
  both variants, and what a compromised adapter can write.
- The adapter is published as Native AOT, so nothing in it builds code or reflects over types at run time. Its
  D-Bus proxies are generated at build time. A publish fails on any trim or AOT warning, including IL2104 and
  IL3053, the summaries the AOT compiler prints for a dependency with such warnings.
- Every value in a frame's telemetry or metadata is of a type the protocol registers: the numeric primitives, `bool`,
  `string` and the other types its JSON context lists. The protocol serialises them through that source-generated
  context, which has no reflection fallback in a Native AOT binary. The adapter tests run with that fallback off, so
  a value of another type fails them.
- A bindkey is never sent unencrypted, never logged and never stored in a checkpoint.
- The bindkey actions are plugin instance actions, so Reeve checks `integrations.manage` before running them. The
  plugin maps no HTTP routes.
- MAC addresses are personal data. The adapter logs them only at `Debug` level, and discovery candidates carry
  them hashed.
- A gone device leaves nothing in the reconnect snapshot, and `MaxTrackedDevices` bounds the snapshot.
- The wire literals above are declared on both sides and change together.
