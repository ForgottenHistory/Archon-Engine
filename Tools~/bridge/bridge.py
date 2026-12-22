"""Send commands to a running Archon game through its debug bridge (Engine.DebugBridge), print the answers.

    python bridge.py "time" "advance 7" "log 20"      # each command's answer in turn
    python bridge.py                                  # read commands from stdin, one a line
    python bridge.py --port 47115 --timeout 900 ...
    python bridge.py --wait 180 "play ROM" "armies ROM"   # right after pressing Play: each command waits for the game
                                                          # to listen and for it to be ready, then goes on at once

A command's answer is printed as is (it may span lines), as plain text: the game takes rich text tags, icons and
term tokens out (--rich keeps them, for checking what a panel shows). The exit code is 1 when a command failed (its answer
then goes to stderr), 2 when the game isn't listening (press Play first). Standard library only.
"""
import argparse
import json
import socket
import sys
import time

DEFAULT_PORT = 47115
# answers that mean the game is still starting: --wait tries the first command again
NOT_YET = ("not ready", "unknown command", "no game running", "the bridge is not running")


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


def wait_ready(command, port, timeout, wait):
    """Retry the first command until the game listens and it answers other than 'not yet'; (ok, text)."""
    end = time.time() + wait
    while True:
        try:
            for _, ok, text in send([command], port, timeout):
                if ok or not any(n in text for n in NOT_YET) or time.time() > end:
                    return ok, text
        except (ConnectionRefusedError, ConnectionError, OSError):
            if time.time() > end:
                raise ConnectionRefusedError()
        time.sleep(0.5)


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("commands", nargs="*", help="commands (default: read from stdin)")
    ap.add_argument("--port", type=int, default=DEFAULT_PORT)
    ap.add_argument("--timeout", type=float, default=900.0, help="seconds to wait for one answer")
    ap.add_argument("--echo", action="store_true", help="print each command before its answer")
    ap.add_argument("--rich", action="store_true", help="answers with the game's markup (richtext on for these commands)")
    ap.add_argument("--wait", type=float, default=0.0,
                    help="seconds to wait for the game to start: each command is tried again while it is not ready yet")
    a = ap.parse_args()
    commands = a.commands or [line.strip() for line in sys.stdin if line.strip()]
    if a.rich:
        commands = ["richtext on"] + commands + ["richtext off"]
    failed = False
    try:
        if a.wait > 0:
            # each command tried again while the game is still starting (systems register theirs as they get ready)
            start = time.time()
            answers = []
            for i, c in enumerate(commands):
                ok, text = wait_ready(c, a.port, a.timeout, max(a.wait - (time.time() - start), 1.0))
                answers.append((c, ok, text + (f"  (ready after {time.time() - start:.0f} s)" if i == 0 and ok else "")))
        else:
            answers = send(commands, a.port, a.timeout)
        for c, ok, text in answers:
            if a.rich and c.startswith("richtext "):
                continue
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
