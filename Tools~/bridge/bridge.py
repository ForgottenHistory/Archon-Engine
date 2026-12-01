"""Send commands to a running Archon game through its debug bridge (Engine.DebugBridge), print the answers.

    python bridge.py "time" "advance 7" "log 20"      # each command's answer in turn
    python bridge.py                                  # read commands from stdin, one a line
    python bridge.py --port 47115 --timeout 900 ...

A command's answer is printed as is (it may span lines). The exit code is 1 when a command failed (its answer
then goes to stderr), 2 when the game isn't listening (press Play first). Standard library only.
"""
import argparse
import json
import socket
import sys

DEFAULT_PORT = 47115


def send(commands, port=DEFAULT_PORT, timeout=900.0):
    """Run commands in order on one connection; yields (command, ok, text)."""
    with socket.create_connection(("127.0.0.1", port), timeout=5) as s:
        s.settimeout(timeout)
        f = s.makefile("rw", encoding="utf-8", newline="\n")
        for c in commands:
            f.write(c.replace("\n", " ") + "\n")
            f.flush()
            line = f.readline()
            if not line:
                raise ConnectionError("the game closed the connection")
            reply = json.loads(line)
            yield c, reply["ok"], reply["text"]


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("commands", nargs="*", help="commands (default: read from stdin)")
    ap.add_argument("--port", type=int, default=DEFAULT_PORT)
    ap.add_argument("--timeout", type=float, default=900.0, help="seconds to wait for one answer")
    ap.add_argument("--echo", action="store_true", help="print each command before its answer")
    a = ap.parse_args()
    commands = a.commands or [line.strip() for line in sys.stdin if line.strip()]
    failed = False
    try:
        for c, ok, text in send(commands, a.port, a.timeout):
            if a.echo:
                print(f"> {c}")
            if ok:
                print(text)
            else:
                failed = True
                print(f"{c}: {text}", file=sys.stderr)
    except (ConnectionRefusedError, socket.timeout) as e:
        if isinstance(e, ConnectionRefusedError):
            print(f"nothing listening on 127.0.0.1:{a.port}: is the game in Play?", file=sys.stderr)
            sys.exit(2)
        print(f"no answer within {a.timeout:.0f} s", file=sys.stderr)
        sys.exit(1)
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
