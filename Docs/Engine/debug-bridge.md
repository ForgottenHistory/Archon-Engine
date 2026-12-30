# Debug Bridge

**Status:** Implemented (`Engine.DebugBridge`)
**Layer:** ENGINE mechanism; the GAME starts it and adds its own commands

## Purpose

A local command line into a running game. A tool, a test script or a coding agent sends a line of text and gets the
answer back, while the game plays in the editor: advance a week, check a trigger, read a tooltip, fire an event, take
a screenshot. It closes the loop that otherwise needs a person at the keyboard: change the code, press Play, then let
the tool check the result itself.

A session recording ([session-recording.md](session-recording.md)) tells what happened afterwards. The bridge asks
and acts while the game runs.

## Protocol

- TCP on `127.0.0.1`, port `DebugBridge.DefaultPort` (47115) unless the game passes another to `Start`. Loopback only.
- A request is one line of UTF-8 text: a command name, a space, its arguments. A connection may send several lines,
  answered in order.
- An answer is one line of JSON: `{"ok": true, "text": "..."}`, or `"ok": false` with the reason. The text may span
  lines (escaped as `\n`).

The client is `Tools~/bridge/bridge.py` (standard library only):

```
python bridge.py "time" "advance 7" "log 20"
python bridge.py --echo < commands.txt
```

It exits with 1 when a command failed and 2 when nothing is listening.

## Threading

The listener and its connections run on background threads. Requests are queued and run on the main thread, one
after another, from a hidden `DontDestroyOnLoad` object's `Update` (so they also run while time is paused). A handler
answers through its `Request` (`Reply` / `Fail`), at once or later. `DebugBridge.Until(request, check)` runs a check
each frame until it returns true. Replies are plain text by default: rich-text tags, icon marks and term tokens are stripped on the main thread (`DebugBridge.Plain`; a game adds its own markup through `AddTextFilter`), so a tool reads them without cleaning; `richtext on` or the client's `--rich` keeps them. `advance` uses it to answer when the days have passed, and `screenshot` to answer
when the file is written. A request still unanswered after `DebugBridge.Timeout` seconds (600) fails.

## Lifetime

- `DebugBridge.Start()` does nothing in a release build (`UNITY_EDITOR || DEVELOPMENT_BUILD` only). A second call
  does nothing either.
- It stops when the application quits, which in the editor means leaving play mode, and at the next play's
  `SubsystemRegistration`. Requests still waiting then fail.
- If the port is taken, it logs a warning and doesn't listen.

## Built-in commands

| Command | Does |
|---|---|
| `help` | lists the commands with their help text |
| `ping` | answers `pong` |
| `time` | date, tick, speed, paused or running |
| `pause`, `speed N` | the TimeManager's pause and speed (0 pauses) |
| `simthread [inline\|blocking\|window\|free]` | where the hours run (`TimeManager.ThreadMode`), or sets it |
| `advance N [hours]` | runs N days (or hours) at `DebugBridge.AdvanceSpeed`, then pauses; answers with the new date |
| `log [N] [all\|warnings\|errors]` | the last N log lines (default: 30 warnings and errors), exceptions with the top of their stack |
| `screenshot [path] [now]` | the game view to a PNG (default `Temp/bridge_screenshot.png`), answers with the path; waits `SettleSeconds` first so panels finish sliding in (`now` skips the wait) |
| `richtext [on\|off]` | replies keep their markup (on) or come back as plain text (off, the default) |
| `hover [FX FY \| off]` | puts the tooltip layer's pointer at a screen fraction (0 0 = bottom left) instead of the mouse (`TooltipLayer.PointerOverride`), so a `screenshot` shows the tooltip there; `off` gives it back to the mouse |
| `click FX FY [right]`, `pick FX FY` | clicks the UI element at a screen fraction as the mouse does, or only names it |
| `key NAME` | presses a key for one frame (a `KeyCode` name: `escape`, `space`, `b`, `f2`, `1`), as the keyboard does for everything that reads hotkeys through `Utils.KeyboardFocus`; answers when the readers have run. Code that reads `Input.GetKeyDown` directly doesn't see it: use `KeyboardFocus.KeyDown`, or `Pressed` in a modal window |
| `camera [wheel N [FX FY] \| pan left\|right\|up\|down S \| record PATH \| mark TEXT \| stop]` | the drawn map camera (look-at point and height in map px, pitch, fov, zoom); injected input through `BaseCameraController.InjectWheel` / `InjectPan` (wheel notches, + = in, the pointer at a screen fraction; a pan held for S seconds), so a camera routine gets the same inputs every run; `record` writes the drawn camera every frame to a TSV (t, phase, camera x y z, look-at x y z: map px, z north from the bottom edge), `mark` names the phase |
| `lookat [X Y \| province ID] [zoom] [now]` | centres the map camera on a map pixel (row 0 = top) or a province, optionally at a zoom (the camera controller's value: small = close); `now` jumps instead of gliding. Alone: where the camera looks and its zoom |

`advance` runs the clock as a player would, at a high speed, instead of stepping ticks directly, so every
per-frame system (UI, AI spread over frames) behaves as it does in play.

## Game commands

```csharp
[RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
static void Register()
{
    DebugBridge.AdvanceSpeed = 50;                 // the game's top speed
    DebugBridge.Start();
    DebugBridge.Register("gold", "N: add gold to the player", r =>
    {
        if (r.Words.Length == 0 || !int.TryParse(r.Words[0], out int n)) { r.Fail("gold N"); return; }
        // ... change the game through its own commands where it has them
        r.Reply($"gold +{n}");
    });
}
```

A request gives `Command`, `Args` (the rest of the line, trimmed) and `Words` (`Args` split on spaces).

Guidelines for game commands:

- **Change state the way a player would.** Go through the game's commands where it has them (`TryExecuteCommand`), so
  validation, recording and the multiplayer path see the change. The bridge is a player at a keyboard, not a second
  simulation.
- **Answer with what a check needs.** Plain text, not markup. A query command (one country's or province's state)
  saves reading the screen.
- **Reuse what the UI shows.** A tooltip command should call the code the UI calls, so the text checked is the text
  shown.

## Files

- `Scripts/Engine/DebugBridge.cs`: the listener, queue, built-in commands.
- `Tools~/bridge/bridge.py`: the client.
