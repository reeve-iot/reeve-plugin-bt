#!/usr/bin/env bash
# Tests the adapter image without a radio: which processes run, as which user and with which capabilities, under
# the privileges Reeve gives each plugin variant (reeve-plugin.json, reeve-plugin.host.json); the D-Bus policies of
# the private bus and of the host; the refusals; and the bindkey store an earlier version left behind.
#
# Usage: tests/container/test-adapter-image.sh <image> [<probe-image>]
#
# The probe image is the image under test plus Python and jeepney (Dockerfile.probe); it is built when not given.
# A fake bluetoothd (dbus_probe.py) stands in for BlueZ: the test hosts have no Bluetooth in their kernels.
set -euo pipefail

IMAGE=${1:?usage: test-adapter-image.sh <image> [<probe-image>]}
PROBE=${2:-}
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
HERE="$ROOT/tests/container"
LABEL="reeve-bt-image-test=$$"
TMP=$(mktemp -d)
failures=0
# The adapter is a Native AOT binary, /app/Reeve.Adapters.Bluetooth; the kernel keeps the first 15 characters of a
# process name.
ADAPTER_PROC=Reeve.Adapters.

ok() { echo "ok   - $*"; }
not_ok() {
  echo "FAIL - $*"
  failures=$((failures + 1))
}
check() { # description, command...
  local what=$1
  shift
  if "$@"; then ok "$what"; else not_ok "$what"; fi
}

cleanup() {
  local ids
  ids=$(docker ps -aq --filter "label=$LABEL")
  [[ -z "$ids" ]] || docker rm -f $ids >/dev/null 2>&1 || true
  ids=$(docker volume ls -q --filter "label=$LABEL")
  [[ -z "$ids" ]] || docker volume rm $ids >/dev/null 2>&1 || true
  rm -rf "$TMP"
}
trap cleanup EXIT

if [[ -z "$PROBE" ]]; then
  PROBE="reeve-bt-image-test-probe:$$"
  if ! docker build --progress=plain -t "$PROBE" --build-arg IMAGE="$IMAGE" -f "$HERE/Dockerfile.probe" "$HERE" \
    >"$TMP/probe-build.log" 2>&1; then
    cat "$TMP/probe-build.log"
    exit 1
  fi
fi

# --- What Reeve's providers render for each variant (cap_drop ALL, cap_add the manifest's, no-new-privileges). ---
declare -A CAP_BIT=([NET_BIND_SERVICE]=10 [NET_ADMIN]=12 [NET_RAW]=13 [SYS_ADMIN]=21)
mask_of() {
  local mask=0 cap
  for cap in "$@"; do mask=$((mask | (1 << ${CAP_BIT[$cap]}))); done
  printf '%016x' "$mask"
}
mapfile -t BUNDLED_CAPS < <(jq -r '.deployment.workloads[0].privileges.capabilities[]' "$ROOT/reeve-plugin.json")
BLUEZ_MASK=$(mask_of NET_ADMIN NET_RAW NET_BIND_SERVICE)
BUNDLED_MASK=$(mask_of "${BUNDLED_CAPS[@]}")
NONE=0000000000000000
BUNDLED_RUN=(--network host --cap-drop ALL --security-opt no-new-privileges --user 0)
for cap in "${BUNDLED_CAPS[@]}"; do BUNDLED_RUN+=(--cap-add "$cap"); done
HOST_FSGROUP=$(jq -r '.deployment.workloads[0].privileges.fsGroup' "$ROOT/reeve-plugin.host.json")
HOST_RUN=(--cap-drop ALL --security-opt no-new-privileges --user 65532:65532 --group-add "$HOST_FSGROUP")
ENV=(-e REEVE_GATEWAY_URL=ws://127.0.0.1:9/workloads/gw/ws/workloads/test -e REEVE_WORKLOAD_TOKEN=rwt_test
  -e REEVE_SPEC_HASH=test -e REEVE_INSTANCE_ID=test -e Bluetooth__BindkeyStorePath=/data/bindkeys.dat)

check "reeve-plugin.json declares the bundled stack's capabilities and no others" \
  test "$BUNDLED_MASK" = "$BLUEZ_MASK"
check "a runtime that sets no user starts the image as uid 65532, as runAsNonRoot needs" \
  test "$(docker run --rm --label "$LABEL" --entrypoint id "$IMAGE" -u)" = 65532

# --- Helpers ---
wait_for_log() { # container, pattern, seconds
  local i
  for ((i = 0; i < $3 * 2; i++)); do
    if docker logs "$1" 2>&1 | grep -- "$2" >/dev/null; then return 0; fi
    if [[ "$(docker inspect -f '{{.State.Running}}' "$1")" != true ]]; then break; fi
    sleep 0.5
  done
  docker logs "$1" 2>&1 | grep -- "$2" >/dev/null
}

# One line per process in the container, other than the probe itself:
# pid ppid name uid(r,e,s,fs) gid(r,e,s,fs) groups CapInh CapPrm CapEff CapBnd CapAmb NoNewPrivs
procs() {
  docker exec "$1" sh -c 'awk -v self="$$" '"'"'
    function emit() { if (pid != "" && pid != self) print pid, ppid, name, uid, gid, (groups == "" ? "-" : groups), inh, prm, eff, bnd, amb, nnp }
    FNR == 1 { emit(); pid = ""; groups = "" }
    /^Name:/ { name = $2 }
    /^Pid:/ { pid = $2 }
    /^PPid:/ { ppid = $2 }
    /^Uid:/ { uid = $2 "," $3 "," $4 "," $5 }
    /^Gid:/ { gid = $2 "," $3 "," $4 "," $5 }
    /^Groups:/ { for (i = 2; i <= NF; i++) groups = groups (groups == "" ? "" : ",") $i }
    /^CapInh:/ { inh = $2 }
    /^CapPrm:/ { prm = $2 }
    /^CapEff:/ { eff = $2 }
    /^CapBnd:/ { bnd = $2 }
    /^CapAmb:/ { amb = $2 }
    /^NoNewPrivs:/ { nnp = $2 }
    END { emit() }'"'"' /proc/[0-9]*/status 2>/dev/null'
}

# Asserts on the processes named $2 in table $1: count, then field=value pairs.
expect_procs() {
  local table=$1 name=$2 count=$3
  shift 3
  local rows
  rows=$(awk -v n="$name" '$3 == n' <<<"$table")
  local found
  found=$(grep -c . <<<"$rows" || true)
  if [[ "$found" != "$count" ]]; then
    not_ok "$count $name process(es), found $found"
    return
  fi
  local pair field want col got all=ok
  for pair in "$@"; do
    field=${pair%%=*}
    want=${pair#*=}
    case $field in
      uid) col=4 ;; gid) col=5 ;; groups) col=6 ;; inh) col=7 ;; prm) col=8 ;; eff) col=9 ;; bnd) col=10 ;;
      amb) col=11 ;; nnp) col=12 ;; *) echo "unknown field $field" >&2; return 1 ;;
    esac
    while read -r got; do
      if [[ "$got" != "$want" ]]; then
        not_ok "$name: $field is $got, expected $want"
        all=
      fi
    done < <(awk -v c="$col" '{ print $c }' <<<"$rows")
  done
  [[ -z "$all" ]] || ok "$count $name process(es) with $*"
}

# No process may hold a capability outside $2, nor run without no_new_privs.
expect_all_within() {
  local table=$1 allowed=$2 pid name eff bnd nnp bad=
  while read -r pid _ name _ _ _ _ _ eff bnd _ nnp; do
    if (((0x$eff & ~0x$allowed) != 0)) || (((0x$bnd & ~0x$allowed) != 0)) || [[ "$nnp" != 1 ]]; then
      not_ok "process $pid ($name) has CapEff $eff, CapBnd $bnd, NoNewPrivs $nnp"
      bad=1
    fi
  done <<<"$table"
  [[ -n "$bad" ]] || ok "every process stays within capabilities $allowed and has no_new_privs"
}

expect_exit() { # description, expected exit code (or nonzero), log pattern, docker run args...
  local what=$1 code=$2 pattern=$3
  shift 3
  local out rc=0
  out=$(timeout 60 docker run --rm --label "$LABEL" "$@" 2>&1) || rc=$?
  if { [[ "$rc" = "$code" ]] || { [[ "$code" = nonzero ]] && [[ "$rc" != 0 ]] && [[ "$rc" != 124 ]]; }; } &&
    grep -q -- "$pattern" <<<"$out"; then
    ok "$what"
  else
    not_ok "$what (exit $rc, expected $code and '$pattern'): $(tail -3 <<<"$out")"
  fi
}

dbus_probe() { # container, user, probe args... -> exit code of the probe
  local c=$1 user=$2 bus=$3
  shift 3
  local rc=0
  docker exec -u "$user" -e DBUS_SYSTEM_BUS_ADDRESS="$bus" "$c" python3 /usr/local/lib/dbus_probe.py "$@" >/dev/null 2>&1 || rc=$?
  echo "$rc"
}

# What Reeve's Docker provider runs for privileges.fsGroup (Reeve.Workloads 1.3.0, DockerVolumeGroupOwnership).
FS_GROUP_HELPER='gid="$1"; shift
for t in find chgrp chmod; do command -v "$t" >/dev/null 2>&1 || exit 127; done
rc=0
for d in "$@"; do
  if [[ -z "$(find "$d" -maxdepth 0 -group "$gid" -perm -2070 2>/dev/null)" ]]; then
    ok=1
    find "$d" -mindepth 1 -xdev ! -group "$gid" -exec chgrp -h "$gid" {} + || ok=0
    find "$d" -mindepth 1 -xdev -type d ! -perm -2070 -exec chmod g+rwxs {} + || ok=0
    find "$d" -mindepth 1 -xdev ! -type d ! -type l ! -perm -060 -exec chmod g+rw {} + || ok=0
    if [[ "$ok" = 1 ]]; then
      chgrp "$gid" "$d" && chmod g+rwxs "$d" || ok=0
    fi
    [[ "$ok" = 1 ]] || rc=1
  fi
done
exit $rc'
reeve_fs_group() { # volume: what Reeve does to a volume of a workload that declares privileges.fsGroup
  docker run --rm --label "$LABEL" --user 0 --entrypoint sh -v "$1:/data" "$IMAGE" -c "$FS_GROUP_HELPER" sh "$HOST_FSGROUP" /data
}

logged() { docker logs "$1" 2>&1 | grep -F -- "$2" >/dev/null; } # container, fixed string

landlock_on() { # container: the entrypoint confined the adapter with Landlock (or the run allows a kernel without)
  if docker logs "$1" 2>&1 | grep -- "Landlock on" >/dev/null; then return 0; fi
  [[ "${REEVE_BT_TEST_ALLOW_NO_LANDLOCK:-}" = 1 ]] && echo "     (this kernel offers no Landlock; allowed by REEVE_BT_TEST_ALLOW_NO_LANDLOCK)"
}

PROBE_MOUNT=(-v "$HERE/dbus_probe.py:/usr/local/lib/dbus_probe.py:ro")
FAKE_BLUETOOTHD=(-v "$HERE/dbus_probe.py:/usr/libexec/bluetooth/bluetoothd:ro")
PRIVATE_BUS=unix:path=/run/reeve-dbus/system_bus_socket

echo "# bluezSource=bundled under the privileges of reeve-plugin.json"
docker volume create --label "$LABEL" "reeve-bt-test-bundled-$$" >/dev/null
bundled=$(docker run -d --label "$LABEL" "${BUNDLED_RUN[@]}" "${ENV[@]}" -e REEVE_BT_BLUEZ_SOURCE=bundled \
  "${FAKE_BLUETOOTHD[@]}" "${PROBE_MOUNT[@]}" -v "reeve-bt-test-bundled-$$:/data" "$PROBE")
check "the adapter starts discovery through the private bus" wait_for_log "$bundled" "Started Bluetooth LE discovery on /org/bluez/hci0" 60
check "bluetoothd owns org.bluez on the private bus" wait_for_log "$bundled" "owns org.bluez" 5
check "bluetoothd answered the adapter" wait_for_log "$bundled" "call org.freedesktop.DBus.ObjectManager.GetManagedObjects" 5
check "the adapter leaves a powered radio's properties alone" \
  bash -c "! docker logs '$bundled' 2>&1 | grep -q 'org.freedesktop.DBus.Properties.Set '"
check "Landlock confines the adapter and dbus-daemon" landlock_on "$bundled"
check "bluetoothd runs without --experimental" bash -c "! docker exec '$bundled' sh -c 'cat /proc/[0-9]*/cmdline 2>/dev/null | tr \"\\0\" \" \"' | grep -q -- --experimental"
table=$(procs "$bundled")
echo "$table" | sed 's/^/     /'
check "PID 1 is the adapter" test "$(awk '$1 == 1 { print $3 }' <<<"$table")" = "$ADAPTER_PROC"
expect_procs "$table" "$ADAPTER_PROC" 1 uid=0,0,0,0 inh=$NONE prm=$NONE eff=$NONE amb=$NONE nnp=1
expect_procs "$table" dbus-daemon 1 uid=0,0,0,0 inh=$NONE prm=$NONE eff=$NONE amb=$NONE nnp=1
expect_procs "$table" bluetoothd 1 uid=0,0,0,0 inh=$NONE prm=$BLUEZ_MASK eff=$BLUEZ_MASK amb=$NONE nnp=1
expect_procs "$table" reeve-bt-entryp 1 prm=$BLUEZ_MASK eff=$BLUEZ_MASK nnp=1
expect_all_within "$table" "$BLUEZ_MASK"
check "only bluetoothd and its restart loop hold capabilities" \
  test -z "$(awk -v none=$NONE '$9 != none && $3 != "bluetoothd" && $3 != "reeve-bt-entryp" && $3 != "sleep"' <<<"$table")"
check "the private bus refuses a connection from uid 65532" test "$(dbus_probe "$bundled" 65532 "$PRIVATE_BUS" call-bluez)" = 4
check "the private bus lets no one own another name" test "$(dbus_probe "$bundled" 0 "$PRIVATE_BUS" request-name org.example.Test)" = 3
check "the private bus lets root call org.bluez" test "$(dbus_probe "$bundled" 0 "$PRIVATE_BUS" call-bluez)" = 0
check "the bindkey master key is created readable by root only" \
  test "$(docker exec "$bundled" stat -c '%u:%g %a' /data/bindkeys.dat.key)" = "0:0 600"

old_pid=$(awk '$3 == "bluetoothd" { print $1 }' <<<"$table")
docker exec "$bundled" kill "$old_pid"
restarted=
for _ in $(seq 1 30); do
  new_pid=$(procs "$bundled" | awk '$3 == "bluetoothd" { print $1 }')
  if [[ -n "$new_pid" ]] && [[ "$new_pid" != "$old_pid" ]]; then restarted=1; break; fi
  sleep 0.5
done
check "the restart loop starts bluetoothd again when it exits" test -n "$restarted"
table=$(procs "$bundled")
expect_procs "$table" bluetoothd 1 uid=0,0,0,0 inh=$NONE prm=$BLUEZ_MASK eff=$BLUEZ_MASK amb=$NONE nnp=1
check "the adapter keeps running across a bluetoothd restart" test "$(awk '$1 == 1 { print $3 }' <<<"$table")" = "$ADAPTER_PROC"
check "bluetoothd takes org.bluez again after a restart" \
  test "$(docker logs "$bundled" 2>&1 | grep -c 'owns org.bluez')" -ge 2

echo "# A compromised adapter under the privileges of reeve-plugin.json"
compromised=$(docker run -d --label "$LABEL" "${BUNDLED_RUN[@]}" "${ENV[@]}" -e REEVE_BT_BLUEZ_SOURCE=bundled \
  "${FAKE_BLUETOOTHD[@]}" -v "$HERE/compromised-adapter.sh:/app/Reeve.Adapters.Bluetooth:ro" \
  -v "reeve-bt-test-bundled-$$:/data" "$PROBE")
check "the compromised adapter ran its attempts" wait_for_log "$compromised" "compromised-adapter] done" 30
if landlock_on "$compromised" && ! docker logs "$compromised" 2>&1 | grep -- "Landlock on" >/dev/null; then
  echo "     (attempts not checked without Landlock)"
else
  for attempt in "write the sleep the restart loop runs" "write the entrypoint" "write a library bluetoothd loads" \
    "create /etc/ld.so.preload" "rename a directory in /" "write bluetoothd's state"; do
    check "a compromised adapter may not $attempt" logged "$compromised" "] denied: $attempt"
  done
fi
for attempt in "write the bindkey store's directory" "write /tmp"; do
  check "the adapter may still $attempt" logged "$compromised" "] ALLOWED: $attempt"
done
table=$(procs "$compromised")
check "the stand-in ran as PID 1 with the adapter's privileges" \
  test "$(awk '$1 == 1 { print $4, $8, $9, $12 }' <<<"$table")" = "0,0,0,0 $NONE $NONE 1"

echo "# bluezSource=host under the privileges of reeve-plugin.host.json"
mkdir -p "$TMP/hostbus"
chmod 0755 "$TMP" "$TMP/hostbus"
# A host as the operator documentation leaves it: a system user with uid 65532 (the image's own reeve user is
# removed first, as a host does not have it), the policy file, dbus-daemon and bluetoothd running as root. Another
# local user, 65531, stands for everyone else.
hostbus=$(docker run -d --label "$LABEL" --user 0 --entrypoint sh -v "$TMP/hostbus:/hostbus" \
  -v "$HERE/host-system.conf:/test/host-system.conf:ro" \
  -v "$ROOT/deploy/host-bluez/reeve-bluetooth.conf:/test/reeve-bluetooth.conf:ro" "${PROBE_MOUNT[@]}" \
  -e DBUS_SYSTEM_BUS_ADDRESS=unix:path=/hostbus/system_bus_socket "$PROBE" -c '
    userdel reeve
    useradd --system --uid 65532 --user-group --no-create-home --shell /usr/sbin/nologin reeve-bluetooth
    useradd --system --uid 65531 --user-group --no-create-home --shell /usr/sbin/nologin someone-else
    dbus-uuidgen --ensure=/etc/machine-id
    dbus-daemon --config-file=/test/host-system.conf --fork
    exec python3 /usr/local/lib/dbus_probe.py fake-bluez')
check "the stand-in host bus is up with org.bluez" wait_for_log "$hostbus" "owns org.bluez" 20
HOST_BUS=unix:path=/hostbus/system_bus_socket
HCI0=/org/bluez/hci0
check "BlueZ's own policy lets any local user call org.bluez (the file narrows uid 65532 only)" \
  test "$(dbus_probe "$hostbus" 65531 "$HOST_BUS" call-bluez)" = 0
check "dbus-daemon refuses a uid the host does not know, hence the documented host user" \
  test "$(dbus_probe "$hostbus" 65530 "$HOST_BUS" call-bluez)" = 4
check "uid 65532 may list BlueZ's objects" test "$(dbus_probe "$hostbus" 65532 "$HOST_BUS" call-bluez)" = 0
check "uid 65532 may start discovery" \
  test "$(dbus_probe "$hostbus" 65532 "$HOST_BUS" call-bluez org.bluez.Adapter1 StartDiscovery $HCI0)" = 0
for denied in "org.freedesktop.DBus.Properties Set $HCI0" "org.bluez.Adapter1 RemoveDevice $HCI0" \
  "org.bluez.Device1 Pair $HCI0/dev_00_00_5E_00_53_01" "org.bluez.Device1 Connect $HCI0/dev_00_00_5E_00_53_01" \
  "org.bluez.AgentManager1 RegisterAgent /org/bluez" "org.bluez.ProfileManager1 RegisterProfile /org/bluez"; do
  # shellcheck disable=SC2086 # interface, member and path
  check "uid 65532 may not call ${denied% *}" test "$(dbus_probe "$hostbus" 65532 "$HOST_BUS" call-bluez $denied)" = 3
done
check "uid 65532 may not own org.bluez" test "$(dbus_probe "$hostbus" 65532 "$HOST_BUS" request-name org.bluez)" = 3

docker volume create --label "$LABEL" "reeve-bt-test-host-$$" >/dev/null
reeve_fs_group "reeve-bt-test-host-$$"
host=$(docker run -d --label "$LABEL" "${HOST_RUN[@]}" "${ENV[@]}" -e REEVE_BT_BLUEZ_SOURCE=host \
  -e REEVE_BT_HOST_DBUS_DIR=/var/run/dbus -v "$TMP/hostbus:/var/run/dbus:ro" -v "reeve-bt-test-host-$$:/data" "$PROBE")
check "the adapter starts discovery through the host's bus as uid 65532" wait_for_log "$host" "Started Bluetooth LE discovery on /org/bluez/hci0" 60
check "the host's bluetoothd answered the adapter" \
  bash -c "docker logs '$hostbus' 2>&1 | grep -c 'GetManagedObjects' | awk '\$1 >= 2 { ok = 1 } END { exit !ok }'"
table=$(procs "$host")
echo "$table" | sed 's/^/     /'
check "the adapter is the only process in the container" test "$(grep -c . <<<"$table")" = 1
check "Landlock confines the adapter" landlock_on "$host"
expect_procs "$table" "$ADAPTER_PROC" 1 uid=65532,65532,65532,65532 gid=65532,65532,65532,65532 \
  inh=$NONE prm=$NONE eff=$NONE bnd=$NONE amb=$NONE nnp=1
check "the bindkey master key belongs to uid 65532, readable by it only" \
  test "$(docker exec "$host" stat -c '%u %a' /data/bindkeys.dat.key)" = "65532 600"

echo "# A bindkey store written by root under an earlier version, handed to the host variant"
legacy_store() { # volume
  docker volume create --label "$LABEL" "$1" >/dev/null
  docker run --rm --label "$LABEL" --user 0 --entrypoint sh -v "$1:/data" "$IMAGE" -c \
    'umask 077 && head -c 32 /dev/urandom > /data/bindkeys.dat.key && echo "{}" > /data/bindkeys.dat && sha256sum /data/bindkeys.dat.key'
}
key_sum=$(legacy_store "reeve-bt-test-legacy-$$" | awk '{ print $1 }')
reeve_fs_group "reeve-bt-test-legacy-$$"
legacy=$(docker run -d --label "$LABEL" "${HOST_RUN[@]}" "${ENV[@]}" -e REEVE_BT_BLUEZ_SOURCE=host \
  -v "$TMP/hostbus:/var/run/dbus:ro" -v "reeve-bt-test-legacy-$$:/data" "$PROBE")
check "the adapter starts on a root-owned store given to its group" wait_for_log "$legacy" "Started Bluetooth LE discovery on /org/bluez/hci0" 60
check "the master key is rewritten as the adapter's own, readable by it only" \
  test "$(docker exec "$legacy" stat -c '%u %a' /data/bindkeys.dat.key /data/bindkeys.dat | sort -u)" = "65532 600"
check "the master key keeps its content" \
  test "$(docker exec "$legacy" sha256sum /data/bindkeys.dat.key | awk '{ print $1 }')" = "$key_sum"

legacy_store "reeve-bt-test-unreadable-$$" >/dev/null
expect_exit "without the group, a store the adapter cannot read fails the start instead of loading empty" nonzero \
  "UnauthorizedAccessException" "${HOST_RUN[@]}" "${ENV[@]}" -e REEVE_BT_BLUEZ_SOURCE=host \
  -v "$TMP/hostbus:/var/run/dbus:ro" -v "reeve-bt-test-unreadable-$$:/data" "$PROBE"

echo "# Refusals"
expect_exit "the bundled stack refuses to start without root" 78 "needs the container to start as root" \
  --cap-drop ALL --security-opt no-new-privileges "${ENV[@]}" "$IMAGE"
expect_exit "the bundled stack refuses to start next to the host's system bus" 78 "D-Bus socket is mounted" \
  "${BUNDLED_RUN[@]}" "${ENV[@]}" -v "$TMP/hostbus:/run/dbus:ro" "$IMAGE"
expect_exit "bluezSource=host refuses to run as root" 78 "runs as root" \
  "${BUNDLED_RUN[@]}" "${ENV[@]}" -e REEVE_BT_BLUEZ_SOURCE=host -v "$TMP/hostbus:/var/run/dbus:ro" "$IMAGE"
expect_exit "bluezSource=host refuses to start without the host's bus" 78 "no D-Bus socket" \
  "${HOST_RUN[@]}" "${ENV[@]}" -e REEVE_BT_BLUEZ_SOURCE=host "$IMAGE"
expect_exit "an unknown bluezSource is refused" 78 "unknown REEVE_BT_BLUEZ_SOURCE" \
  "${BUNDLED_RUN[@]}" "${ENV[@]}" -e REEVE_BT_BLUEZ_SOURCE=hosted "$IMAGE"

if [[ "$failures" -ne 0 ]]; then
  echo "$failures check(s) failed"
  for c in "$bundled" "$host"; do
    echo "--- logs of $c"
    docker logs "$c" 2>&1 | grep -v '^ ' | tail -40
  done
  exit 1
fi
echo "all checks passed"
