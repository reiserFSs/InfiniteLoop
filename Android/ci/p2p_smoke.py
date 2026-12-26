"""Talks to AscNet.P2P the way AscNet and the launcher do: newline-separated JSON on 127.0.0.1. For CI only."""

import json
import socket
import sys
import time


class Bridge:
    def __init__(self, port, wait):
        deadline = time.monotonic() + wait
        while True:
            try:
                self.socket = socket.create_connection(("127.0.0.1", port), 3)
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise
                time.sleep(0.5)
        self.lines = self.socket.makefile("r", encoding="utf-8")
        ready = self.event("ready", 10)
        self.id = ready["node_id"]
        self.inbound_queue = ready.get("inbound_queue", False)

    def send(self, **command):
        self.socket.sendall((json.dumps(command) + "\n").encode())

    def event(self, name, seconds, want=lambda event: True):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            self.socket.settimeout(max(0.1, deadline - time.monotonic()))
            line = self.lines.readline()
            if not line:
                raise EOFError("the program closed the connection")
            event = json.loads(line)
            if event["event"] == "error":
                print("error:", event["message"])
            if event["event"] == name and want(event):
                return event
        raise TimeoutError(name)

    def network(self, seconds):
        deadline = time.monotonic() + seconds
        while time.monotonic() < deadline:
            self.send(op="status")
            if self.event("status", 10)["network"]:
                return True
            time.sleep(1)
        return False

    def direct_chat(self, sender, seconds):
        if not self.inbound_queue:
            return self.event("direct_chat", seconds, lambda event: event["from_peer"] == sender)
        deadline = time.monotonic() + seconds
        cursor = 0
        while time.monotonic() < deadline:
            self.send(op="read_inbound", after=cursor)
            batch = self.event("inbound_pending", min(5, max(0.1, deadline - time.monotonic())))
            for delivery in batch["deliveries"]:
                cursor = delivery["id"]
                event = delivery["payload"]
                if event["event"] == "direct_chat" and event["from_peer"] == sender:
                    self.send(op="ack_inbound", ids=[cursor])
                    return event
            time.sleep(0.5)
        raise TimeoutError("direct_chat")


def pair(first, second):
    begin = time.monotonic()
    phone, computer = Bridge(first, 240), Bridge(second, 30)
    print(f"both answer after {time.monotonic() - begin:.0f} s")
    for bridge, name in ((phone, "Phone"), (computer, "Computer")):
        begin = time.monotonic()
        print(f"{name}: network {bridge.network(60)} after {time.monotonic() - begin:.0f} s")
        bridge.send(op="hello", profile={"name": name, "level": 80})
    time.sleep(5)
    for sender, receiver, name in ((phone, computer, "Computer"), (computer, phone, "Phone")):
        begin = time.monotonic()
        sender.send(op="add_peer", peer_id=receiver.id)
        profile = sender.event("peer_profile", 60, lambda event: event["peer_id"] == receiver.id)["profile"]
        assert profile["name"] == name, profile
        sender.send(op="send_dm", peer_id=receiver.id, msg={"msg_type": 1, "content": f"to {name}", "nick_name": "x"})
        message = receiver.direct_chat(sender.id, 60)["msg"]
        assert message["content"] == f"to {name}", message
        print(f"profile and message to {name} in {time.monotonic() - begin:.1f} s")


def main(arguments):
    if arguments == ["absent"]:
        try:
            socket.create_connection(("127.0.0.1", 2336), 3).close()
        except OSError:
            return
        raise SystemExit("online play is running")
    if arguments == ["identity"]:
        print(Bridge(2336, 20).id)
        return
    if len(arguments) == 3 and arguments[0] == "pair":
        pair(int(arguments[1]), int(arguments[2]))
        return
    raise SystemExit(__doc__)


main(sys.argv[1:])
