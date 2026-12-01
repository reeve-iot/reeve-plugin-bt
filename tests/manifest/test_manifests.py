#!/usr/bin/env python3
"""Tests the two plugin manifests with the Reeve backend's own code, through Reeve.PluginDev:

  reeve-plugin.json       the bundled BlueZ stack (root container, NET_ADMIN, NET_RAW, NET_BIND_SERVICE, host network)
  reeve-plugin.host.json  the host's BlueZ (uid 65532, no capabilities, no host network, the host's bus read-only)

`reeve-plugindev deploy validate` runs the backend's strict parser and the published schema; `deploy render` renders
the Kubernetes objects and the Docker Compose service from the same desired spec the backend's providers use. The
tests check that each variant gets the privileges it documents and no others, and that the two variants differ in
nothing else that the plugin depends on.

Usage: tests/manifest/test_manifests.py <path to reeve-plugindev>   (needs PyYAML)
"""
import copy
import json
import pathlib
import subprocess
import sys
import tempfile

import yaml

ROOT = pathlib.Path(__file__).resolve().parents[2]
BUNDLED = ROOT / "reeve-plugin.json"
HOST = ROOT / "reeve-plugin.host.json"
BLUEZ_CAPS = {"NET_ADMIN", "NET_RAW", "NET_BIND_SERVICE"}
ADAPTER_UID = 65532

failures = []


def check(what, condition):
    print(("ok   - " if condition else "FAIL - ") + what)
    if not condition:
        failures.append(what)


def plugindev(*args):
    result = subprocess.run([PLUGINDEV, *args], capture_output=True, text=True)
    return result.returncode, result.stdout + result.stderr


def render(manifest, provider, params=None):
    out = pathlib.Path(tempfile.mkdtemp())
    args = ["deploy", "render", str(manifest), "--provider", provider, "--out", str(out), "--plugin-type-id", "bluetooth"]
    if params:
        args += ["--params", json.dumps(params)]
    code, output = plugindev(*args)
    if code != 0:
        raise SystemExit(f"render {manifest.name} {provider} failed:\n{output}")
    files = list(out.glob("*.yaml"))
    documents = [d for f in files for d in yaml.safe_load_all(f.read_text()) if d]
    if provider == "compose":
        (service,) = documents[0]["services"].values()
        return service
    (deployment,) = [d for d in documents if d.get("kind") in ("Deployment", "DaemonSet", "StatefulSet")]
    return deployment["spec"]["template"]["spec"]


def container(pod):
    (c,) = pod["containers"]
    return c


def env_of(workload):
    return {e["name"]: e["from"] for e in workload["env"]}


def host_path_volumes(pod):
    return {v["name"]: v["hostPath"]["path"] for v in pod.get("volumes", []) if "hostPath" in v}


def main():
    bundled_manifest = json.loads(BUNDLED.read_text())
    host_manifest = json.loads(HOST.read_text())

    for manifest in (BUNDLED, HOST):
        code, output = plugindev("deploy", "validate", str(manifest))
        check(f"{manifest.name} passes the backend's parser and the published schema", code == 0 and "PASS" in output)
        if code != 0:
            print(output)

    # --- Both variants are the same plugin; only the deployment's privileges and what follows from them differ. ---
    (bw,) = bundled_manifest["deployment"]["workloads"]
    (hw,) = host_manifest["deployment"]["workloads"]
    top = lambda m: {k: v for k, v in m.items() if k not in ("displayName", "description", "deployment")}
    check("the two manifests describe the same plugin", top(bundled_manifest) == top(host_manifest))
    check("the host variant keeps the workload id the plugin sends commands to", hw["id"] == bw["id"] == "ble-adapter")
    for field in ("image", "kind", "volumes", "health", "extensions"):
        check(f"the host variant keeps the workload's {field}", hw[field] == bw[field])
    bundled_env, host_env = env_of(bw), env_of(hw)
    check("the bundled variant selects the bundled BlueZ", bundled_env.get("REEVE_BT_BLUEZ_SOURCE") == "literal:bundled")
    check("the host variant selects the host's BlueZ", host_env.get("REEVE_BT_BLUEZ_SOURCE") == "literal:host")
    check("the host variant tells the entrypoint where the host's bus is mounted",
          host_env.get("REEVE_BT_HOST_DBUS_DIR") == "parameter:dbusHostPath")
    same_env = {k: v for k, v in bundled_env.items() if k != "REEVE_BT_BLUEZ_SOURCE"}
    check("the host variant passes the adapter the same settings",
          all(host_env.get(k) == v for k, v in same_env.items()))
    bundled_params = {p["name"] for p in bw["parameters"]}
    host_params = {p["name"] for p in hw["parameters"]}
    check("the host variant offers every parameter of the bundled one", bundled_params <= host_params)

    # --- Bundled: the manifest, then what Docker and Kubernetes get. ---
    priv = bw["privileges"]
    check("bundled: capabilities NET_ADMIN, NET_RAW and NET_BIND_SERVICE only", set(priv["capabilities"]) == BLUEZ_CAPS)
    check("bundled: the container starts as root", priv.get("runAsRoot") is True)
    check("bundled: host networking", bw["network"].get("hostNetwork") is True)
    check("bundled: no host D-Bus and no host paths",
          not priv.get("hostDbus") and not priv.get("hostPaths") and not priv.get("devices"))

    compose = render(BUNDLED, "compose")
    check("bundled/compose: every capability is dropped first", compose.get("cap_drop") == ["ALL"])
    check("bundled/compose: only the BlueZ capabilities are added", set(compose.get("cap_add", [])) == BLUEZ_CAPS)
    check("bundled/compose: no-new-privileges", "no-new-privileges:true" in compose.get("security_opt", []))
    check("bundled/compose: root", str(compose.get("user")) == "0")
    check("bundled/compose: host network", compose.get("network_mode") == "host")
    check("bundled/compose: nothing of the host is mounted",
          all(not str(v).startswith("/") for v in compose.get("volumes", [])))

    pod = render(BUNDLED, "kubernetes")
    sc = container(pod)["securityContext"]
    check("bundled/k8s: hostNetwork", pod.get("hostNetwork") is True)
    check("bundled/k8s: every capability is dropped first", sc["capabilities"].get("drop") == ["ALL"])
    check("bundled/k8s: only the BlueZ capabilities are added", set(sc["capabilities"].get("add", [])) == BLUEZ_CAPS)
    check("bundled/k8s: allowPrivilegeEscalation false", sc.get("allowPrivilegeEscalation") is False)
    check("bundled/k8s: runs as uid 0", sc.get("runAsUser") == 0 and sc.get("runAsNonRoot") is False)
    check("bundled/k8s: no hostPath volume", host_path_volumes(pod) == {})

    # --- Host: the manifest, then what Docker and Kubernetes get. ---
    priv = hw["privileges"]
    check("host: no capabilities", not priv.get("capabilities"))
    check("host: not root, not privileged", not priv.get("runAsRoot") and not priv.get("privileged"))
    check("host: no host networking", not (hw.get("network") or {}).get("hostNetwork"))
    check("host: the host's system bus", priv.get("hostDbus") is True)
    check(f"host: the volume belongs to group {ADAPTER_UID}", priv.get("fsGroup") == ADAPTER_UID)
    check("host: needs org.bluez on the host",
          any(r["kind"] == "dbus-service" and r.get("name") == "org.bluez" for r in hw.get("hostRequirements", [])))

    compose = render(HOST, "compose")
    check("host/compose: every capability is dropped", compose.get("cap_drop") == ["ALL"] and not compose.get("cap_add"))
    check("host/compose: no-new-privileges", "no-new-privileges:true" in compose.get("security_opt", []))
    check(f"host/compose: uid {ADAPTER_UID}", str(compose.get("user")) == f"{ADAPTER_UID}:{ADAPTER_UID}")
    check("host/compose: not on the host network", "network_mode" not in compose)
    check("host/compose: the host's bus, read-only", "/var/run/dbus:/var/run/dbus:ro" in compose.get("volumes", []))
    check("host/compose: the entrypoint is told where", compose["environment"].get("REEVE_BT_HOST_DBUS_DIR") == "/var/run/dbus")

    pod = render(HOST, "kubernetes")
    c = container(pod)
    sc = c["securityContext"]
    check("host/k8s: no hostNetwork", not pod.get("hostNetwork"))
    check("host/k8s: every capability is dropped", sc["capabilities"].get("drop") == ["ALL"] and not sc["capabilities"].get("add"))
    check("host/k8s: allowPrivilegeEscalation false", sc.get("allowPrivilegeEscalation") is False)
    check("host/k8s: runAsNonRoot, with the image's numeric user", sc.get("runAsNonRoot") is True and "runAsUser" not in sc)
    check("host/k8s: not privileged", not sc.get("privileged"))
    check(f"host/k8s: fsGroup {ADAPTER_UID}", pod.get("securityContext", {}).get("fsGroup") == ADAPTER_UID)
    check("host/k8s: the host's bus is the only hostPath", set(host_path_volumes(pod).values()) == {"/var/run/dbus"})
    mounts = {m["mountPath"]: m for m in c["volumeMounts"]}
    check("host/k8s: the host's bus is mounted read-only", mounts.get("/var/run/dbus", {}).get("readOnly") is True)

    compose = render(HOST, "compose", {"dbusHostPath": "/run/dbus"})
    check("host/compose: dbusHostPath moves the mount and the entrypoint follows",
          "/run/dbus:/run/dbus:ro" in compose.get("volumes", [])
          and compose["environment"].get("REEVE_BT_HOST_DBUS_DIR") == "/run/dbus")

    # --- The image runs the host variant as its own user: Kubernetes needs a numeric USER for runAsNonRoot. ---
    dockerfile = (ROOT / "src/Reeve.Adapters.Bluetooth/Dockerfile").read_text()
    check(f"the image's USER is {ADAPTER_UID}:{ADAPTER_UID}", f"\nUSER {ADAPTER_UID}:{ADAPTER_UID}\n" in dockerfile)

    if failures:
        print(f"{len(failures)} check(s) failed")
        sys.exit(1)
    print("all checks passed")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print(__doc__, file=sys.stderr)
        sys.exit(2)
    PLUGINDEV = sys.argv[1]
    main()
