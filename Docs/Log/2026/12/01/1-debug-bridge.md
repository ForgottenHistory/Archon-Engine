# Debug bridge

**Date:** 2026-12-01
**Area:** Engine (`Engine.DebugBridge`), tools (`Tools~/bridge/bridge.py`)

## What

A local TCP command line into a running game ([debug-bridge.md](../../../../Engine/debug-bridge.md)): one text line
in, one JSON line out, commands run on the main thread between frames. Built in: help, ping, time, pause, speed,
advance (answers when the days have passed), log (the last warnings and errors), screenshot. Games register their
own commands.

## Why

Testing a change to scripted content or tooltips meant a person pressing Play, finding the right screen and
reporting back. With the bridge, a coding agent can drive the game itself once it runs: advance time, ask the
script world a question, read a tooltip's text, take a screenshot and read it.

## Decisions

- **TCP on loopback, JSON answers.** The standard library's socket works from any client, `curl`-like tools
  included. A named pipe would be Windows-only. One JSON line per answer keeps multi-line texts (tooltips) intact.
- **Main thread, queued.** Game state and Unity objects are main-thread only. Handlers may answer later
  (`DebugBridge.Until`), so a request can span frames (advance N days) without blocking the game.
- **Advance by running the clock.** It sets a high speed and pauses at the target tick, rather than calling the
  tick loop directly, so per-frame systems behave as in play.
- **Editor and development builds only.** `Start` compiles to nothing in a release build.
- **Stops on leaving play mode** (`Application.quitting`). With domain reload off, a static listener would
  otherwise keep accepting connections nobody answers.
