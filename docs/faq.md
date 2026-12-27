# FAQ

## Problems

### The adapter shows offline

The adapter has no session with the gateway: its container is not running or crash-loops, it cannot reach the
gateway URL, or the gateway refuses its token.

Check that the adapter workload is running, read its log for connect failures, and check that the gateway URL
Reeve gives the workload is reachable from the node.

### The adapter crash-loops on start

The gateway URL is missing or malformed, or the bindkey store path is not writable. The adapter reads its gateway
settings from the `REEVE_*` environment variables that Reeve sets and stops at once without a usable URL. A URL
that parses but does not answer is retried and logged as a failed connect instead.

Check that `REEVE_GATEWAY_URL`, `REEVE_WORKLOAD_TOKEN`, `REEVE_SPEC_HASH` and `REEVE_INSTANCE_ID` are set on the
adapter, and that the bindkey volume is mounted writable at `/data`.

A store the adapter cannot read also stops it at start (`UnauthorizedAccessException` on `bindkeys.dat` or
`bindkeys.dat.key`), rather than loading empty and overwriting the keys later. In the host BlueZ variant that
means the volume was not handed to group 65532: Reeve does that for `privileges.fsGroup`; a volume prepared by
hand needs `chgrp -R 65532` and `chmod -R g+rwX` on it. In the bundled variant it means the store came from the
host BlueZ variant, which leaves it to uid 65532; give both files back to root with `chown 0:0`, from outside the
adapter's container, whose root may not change owners (see [Host BlueZ](operations/README.md#host-bluez)).

### The entrypoint refuses to start (exit code 78)

The entrypoint found a configuration it will not run, and its log says which:

- "needs the container to start as root": the bundled variant was started as another user. The image's default
  user is 65532, for the host BlueZ variant; Reeve starts the bundled variant as root because its manifest
  declares `runAsRoot`, and by hand it is `docker run --user 0`.
- "a D-Bus socket is mounted": the bundled variant found a host system bus at `/run/dbus`. Its processes run as
  uid 0, which is root on the host's bus. Remove the mount, or use the host BlueZ variant.
- "runs as root": the host BlueZ variant was started as root. It runs as uid 65532 only; under Reeve that is what
  `reeve-plugin.host.json` asks for.
- "no D-Bus socket": the host BlueZ variant found no `system_bus_socket` in the mounted directory. Check the
  `dbusHostPath` parameter and that the host runs `dbus-daemon`.

### `l2cap EADDRINUSE`, or bluetoothd cannot register the controller

A `bluetoothd` on the host is bound to the same radio, or the container lacks `NET_BIND_SERVICE`, which the
bundled `bluetoothd` needs for the privileged L2CAP channels it opens (SDP and ATT over BR/EDR).

Stop the host's `bluetoothd` for that radio, or switch to the host BlueZ variant, which uses it. Run the bundled
variant with host networking and `NET_ADMIN`, `NET_RAW` and `NET_BIND_SERVICE`.

### The adapter's log says the kernel offers no Landlock

The bundled variant starts without Landlock: the node's kernel lacks it (it is not in `/sys/kernel/security/lsm`),
or the runtime's seccomp profile blocks the `landlock_*` system calls. The adapter works, and its capabilities are
narrowed as usual, but a compromised adapter could reach `bluetoothd`'s capabilities through the container's
filesystem (see [Privileges](operations/README.md#privileges)).

Use a kernel with Landlock (Linux 5.13 or later, `landlock` in the boot parameter `lsm=` if the distribution leaves
it out), or the host BlueZ plugin, which runs without root and needs no Landlock for that.

### The host BlueZ variant cannot reach org.bluez

The adapter's log shows `AccessDenied`, a refused or reset D-Bus connection, or `ServiceUnknown` for `org.bluez`.

- `AccessDenied` on `Properties.Set`: the host's radio is off, and uid 65532 may not power it. Power it on the
  host (`bluetoothctl power on`, or `AutoEnable=true` in `/etc/bluetooth/main.conf`).
- `AccessDenied` on another call: the host's D-Bus policy is stricter than BlueZ's own and does not let uid 65532
  scan. Install `deploy/host-bluez/reeve-bluetooth.conf` in `/etc/dbus-1/system.d/` and reload the bus.
- A refused or reset connection: the host has no user with uid 65532, and `dbus-daemon` refuses uids it does not
  know. Create one (see [Host BlueZ](operations/README.md#host-bluez)). With Kubernetes user namespaces
  (`security.userNamespace`) the bus sees another uid; turn them off for the adapter.
- `ServiceUnknown`: `bluetoothd` is not running on the host. Start it (`systemctl enable --now bluetooth`).
- `Connection closed by peer` on the first call, while uid 65532 exists: the host's bus mediates D-Bus with
  AppArmor (Ubuntu's does by default), and the container's AppArmor profile allows no D-Bus. The host's audit log
  shows `apparmor="DENIED" operation="dbus_method_call"` with `member="Hello"`. Load
  `deploy/host-bluez/reeve-bluetooth-host.apparmor` and set the instance parameter `security.appArmorProfile` to
  `reeve-bluetooth-host` (see [Host BlueZ](operations/README.md#host-bluez), step 6).
- The adapter does not start after setting `security.appArmorProfile`: Docker refuses the container, or the pod
  stays in `CreateContainerError`, saying AppArmor could not apply the profile. The node has not loaded it, or has
  no AppArmor. Load it there, or clear the parameter on a host whose bus does not mediate D-Bus.

### The adapter reports Degraded

BLE discovery is not running. The health report's last error says why: no Bluetooth adapter was found (the
adapter runs on a node without a radio, or the dongle was unplugged or reset), `bluetoothd` left the bus, the
radio was powered off, or the bundled variant's container lacks `NET_ADMIN` or `NET_RAW`. The adapter keeps retrying and returns
to `Online` by itself once the radio is back. While it is degraded, the Bluetooth plugin's health is `Degraded`
with the same reason.

Check that the node has the dongle, that the adapter is scheduled there (see the `nodeSelector` parameter), and
that it has the capabilities listed in [operations](operations/README.md#installation). An `adapterName` set to a
specific `hciN` stays degraded when the dongle comes back under another index; leave it at `auto`.

### No devices are discovered

The devices are out of range, discovery did not start, or the radio is soft-blocked or its link is down.

Check the range, that `hciconfig` shows the radio up, and that the adapter's health is `Online`. The adapter's
entrypoint unblocks rfkill and raises the link at start; its log warns when it cannot find `bluetoothd`.

### A sensor shows one reading at a time, or refreshes only every few minutes

Many sensors put one reading in each advertisement (temperature, then humidity, then battery) and repeat the
same measurement for minutes, because they measure less often than they advertise.

No fix is needed. The adapter keeps the latest value of each reading, so the device shows them together, and the
values refresh at the sensor's own pace.

### Setting a bindkey reports that the key was not sent

No adapter was online, the device has not been heard yet, or the send failed. The key is saved, and the backend
replica that holds the adapter's session sends it when the device is next heard.

With several backend replicas that is not guaranteed: run **Set device bindkey** again while the adapter is
online and the device is advertising. An adapter that restarts receives every saved key by itself.

### A tag that is gone stays present, or a sensor that is gone stays online

The adapter reports a silent device after `OfflineTimeoutMinutes`, also when it was restarted in the meantime. It cannot
do so while it is not running, has no session with Reeve, or restarts more often than the timeout. It has also
forgotten the device when `devices.json` on the bindkey volume was lost or unreadable: the volume was recreated, the
adapter moved to a node that does not have it, or the adapter was killed within 15 seconds of first hearing the
device.

Check that the adapter is running and connected, and wait for the timeout. If its log says that the list of announced
devices cannot be read or saved, check the volume. A device the adapter has forgotten keeps its last state until it is
heard again; remove it in Reeve if it is gone for good.

### The adapter logs that it ignores devices

The adapter tracks its limit of devices, `MaxTrackedDevices` (default 512), and all of them are still being heard. It
ignores every other device until a tracked one has gone offline. That can include a device Reeve already knows: one
that made room while it was away and has come back stays offline, or absent, although it is in range.

Raise the `minRssiDbm` parameter, for example to `-85`, so that distant devices are not tracked. A deployment you
render yourself can also raise `Bluetooth__MaxTrackedDevices` (see the
[configuration reference](operations/README.md#adapter)).

### Readings of an encrypted sensor do not decode

The stored bindkey does not match the device, or no bindkey is set.

Set the correct bindkey again; the new one replaces the old one.

### A device is missing from the bindkeys view on one replica

With several backend replicas, only the replica that holds the adapter's session receives its reports
directly. The others learn the device list from the reports Reeve relays to them and from checkpoints. Whether a
device has a key is read from shared plugin storage, so it is the same on every replica.

No action is needed; the view catches up with the next report from the device.

### Encrypted sensors stopped decoding after the bindkey volume was recreated

The adapter's bindkey store and its master key (`bindkeys.dat` and `bindkeys.dat.key`) live on that volume, so
the restarted adapter starts with an empty store.

The keys set through Reeve come back by themselves: the plugin keeps every bindkey and hands it to the restarted
adapter when the device is next heard. Keep the volume persistent (see [operations](operations/README.md#backup))
so readings decode from the first advertisement after a restart.

## Questions

### Why does a nearby phone or beacon never appear as a device?

The adapter tracks a device only once one of its advertisements decodes to a reading, or is an encrypted
MiBeacon frame waiting for its bindkey. Phones and wearables are neither, and they rotate their address. An
iBeacon tag is tracked only when its address is public or static. Any other device with a public or
static address still shows up as a discovery candidate.

### Why does my SwitchBot bot, curtain, plug or lock not appear?

The integration reads advertisements and opens no connections, and those devices are operated over a connection.
Only the SwitchBot sensors are reported: the meters, the Hub 2's readings, and the motion, contact and water leak
sensors. See [supported devices](operations/README.md#supported-devices).

### Why is there no discovery candidate for my device?

A candidate is published only for a public or static random address. Resolvable and non-resolvable private
addresses change every few minutes and the adapter cannot resolve them, so a device that uses one gets no
candidate.

### What happens to a device the adapter has not heard for a long time?

The adapter reports it offline after `OfflineTimeoutMinutes` (default 10), or absent if it is an iBeacon tag. After
`ForgetAfterHours` (default 24) the adapter forgets it, and it leaves the snapshot the adapter sends on
reconnect. Reeve keeps the device. When it is heard again, the adapter announces it afresh.

### Why does setting a bindkey need `integrations.manage`?

The bindkey actions are plugin instance actions, and Reeve allows instance actions to anyone with
`integrations.manage`, the permission for configuring plugins.

### Which library does the adapter use to talk to BlueZ?

The adapter drives BlueZ, bundled or the host's, through `Tmds.DBus.Protocol`, with proxies for the BlueZ interfaces
it uses generated at build time by `Tmds.DBus.Generator` from
[src/Reeve.Adapters.Bluetooth/BlueZ/bluez.xml](../src/Reeve.Adapters.Bluetooth/BlueZ/bluez.xml). Nothing is generated
at run time, so the adapter ships as a Native AOT binary.
