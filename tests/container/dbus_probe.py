#!/usr/bin/python3
"""D-Bus probe for the adapter image tests (tests/container/test-adapter-image.sh).

Run as `bluetoothd` (bind-mounted over the bundled one) or with `fake-bluez`, it stands in for bluetoothd: it takes
org.bluez on the system bus and answers ObjectManager.GetManagedObjects with no objects, which makes the adapter log
that it found no Bluetooth adapter. It logs each call it receives.

The other commands try one thing on the system bus and report it through the exit code:
  request-name NAME  take NAME                        0 taken, 3 refused
  call-bluez [INTERFACE MEMBER]
                     call org.bluez (by default ObjectManager.GetManagedObjects on /)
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
        if member == "GetManagedObjects":
            conn.send(new_method_return(msg, "a{oa{sa{sv}}}", ({},)))
        else:
            conn.send(new_error(msg, "org.freedesktop.DBus.Error.UnknownMethod"))


def call_bluez(interface="org.freedesktop.DBus.ObjectManager", member="GetManagedObjects"):
    conn = connect()
    address = DBusAddress("/", bus_name="org.bluez", interface=interface)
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
        call_bluez(*sys.argv[2:4])
    else:
        print(__doc__, file=sys.stderr)
        sys.exit(2)


if __name__ == "__main__":
    main()
