#!/usr/bin/python3
"""D-Bus probe for the adapter image tests (tests/container/test-adapter-image.sh).

Run as `bluetoothd` (bind-mounted over the bundled one) or with `fake-bluez`, it stands in for bluetoothd: it takes
org.bluez on the system bus and offers one powered adapter, /org/bluez/hci0, enough for the adapter to start
discovery on it. It logs each call it receives.

The other commands try one thing on the system bus and report it through the exit code:
  request-name NAME  take NAME                        0 taken, 3 refused
  call-bluez [INTERFACE MEMBER [PATH]]
                     call org.bluez, without arguments (by default ObjectManager.GetManagedObjects on /)
                                                    0 answered, 3 refused, 5 another error
A connection the bus refuses exits with 4.

The bus is $DBUS_SYSTEM_BUS_ADDRESS, as for the adapter.
"""
import os
import sys

from jeepney import DBusAddress, HeaderFields, MessageType, new_error, new_method_call, new_method_return
from jeepney.bus_messages import message_bus
from jeepney.io.blocking import open_dbus_connection

ACCESS_DENIED = "org.freedesktop.DBus.Error.AccessDenied"
NAME_FLAG_DO_NOT_QUEUE = 4
PRIMARY_OWNER = 1


def log(text):
    print(f"[dbus-probe {os.path.basename(sys.argv[0])} uid={os.getuid()}] {text}", file=sys.stderr, flush=True)


def connect():
    try:
        return open_dbus_connection(bus="SYSTEM")
    except Exception as ex:  # the bus refused the connection or authentication
        log(f"connection refused: {ex!r}")
        sys.exit(4)


def call(conn, msg):
    reply = conn.send_and_get_reply(msg)
    if reply.header.message_type == MessageType.error:
        return None, reply.header.fields.get(HeaderFields.error_name)
    return reply.body, None


def request_name(conn, name):
    body, error = call(conn, message_bus.RequestName(name, NAME_FLAG_DO_NOT_QUEUE))
    if error is not None:
        log(f"RequestName {name}: {error}")
        return False
    log(f"RequestName {name}: {body[0]}")
    return body[0] == PRIMARY_OWNER


ADAPTER_PATH = "/org/bluez/hci0"
ADAPTER_PROPERTIES = {
    "Address": ("s", "00:00:5E:00:53:00"),
    "Name": ("s", "fake"),
    "Powered": ("b", True),
    "Discovering": ("b", False),
}


def fake_bluez():
    conn = connect()
    if not request_name(conn, "org.bluez"):
        sys.exit(3)
    log("owns org.bluez")
    while True:
        msg = conn.receive()
        if msg.header.message_type != MessageType.method_call:
            continue
        fields = msg.header.fields
        member = fields.get(HeaderFields.member)
        interface = fields.get(HeaderFields.interface)
        log(f"call {interface}.{member} on {fields.get(HeaderFields.path)} from {fields.get(HeaderFields.sender)}")
        try:
            answer(conn, msg, member)
        except (IndexError, TypeError) as ex:  # a call without the arguments it needs
            conn.send(new_error(msg, "org.freedesktop.DBus.Error.InvalidArgs", "s", (repr(ex),)))


def answer(conn, msg, member):
    if True:
        if member == "GetManagedObjects":
            objects = {ADAPTER_PATH: {"org.bluez.Adapter1": ADAPTER_PROPERTIES}}
            conn.send(new_method_return(msg, "a{oa{sa{sv}}}", (objects,)))
        elif member == "GetAll":
            conn.send(new_method_return(msg, "a{sv}", (ADAPTER_PROPERTIES if msg.body[0] == "org.bluez.Adapter1" else {},)))
        elif member == "Get" and msg.body[1] in ADAPTER_PROPERTIES:
            conn.send(new_method_return(msg, "v", (ADAPTER_PROPERTIES[msg.body[1]],)))
        elif member in ("SetDiscoveryFilter", "StartDiscovery", "StopDiscovery", "Set"):
            conn.send(new_method_return(msg))
        else:
            conn.send(new_error(msg, "org.freedesktop.DBus.Error.UnknownMethod"))


def call_bluez(interface="org.freedesktop.DBus.ObjectManager", member="GetManagedObjects", path="/"):
    conn = connect()
    address = DBusAddress(path, bus_name="org.bluez", interface=interface)
    body, error = call(conn, new_method_call(address, member))
    if error is not None:
        log(f"{interface}.{member}: {error}")
        sys.exit(3 if error == ACCESS_DENIED else 5)
    log(f"{interface}.{member}: {body!r}")


def main():
    if os.path.basename(sys.argv[0]) == "bluetoothd":
        fake_bluez()
    command = sys.argv[1] if len(sys.argv) > 1 else ""
    if command == "fake-bluez":
        fake_bluez()
    elif command == "request-name":
        sys.exit(0 if request_name(connect(), sys.argv[2]) else 3)
    elif command == "call-bluez":
        call_bluez(*sys.argv[2:5])
    else:
        print(__doc__, file=sys.stderr)
        sys.exit(2)


if __name__ == "__main__":
    main()
