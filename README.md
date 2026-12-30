# Power Supply Widget

Small always-on-top Windows widgets for bench power supplies: one card per output channel, with
the measured voltage and current, a current sparkline, setpoints, and the output switch. It lives
in the notification area. A larger control app can be opened from the menu when you need more
settings.

Proof of concept. The first driver covers the HP / Agilent / Keysight 663xxB/D family (66309D,
66319D, 66311B, …) over VISA (GPIB, USB, LAN).

![Widgets for both outputs of a simulated 66309D: on (green status rail) and after a fuse trip (red)](docs/screenshot.png)

## Download

Get the latest `PowerSupplyWidget-<version>-win-x64.zip` from
[Releases](https://github.com/samo4/PowerSupplyWidget/releases), unzip it and run
`PowerSupplyWidget.exe`. It is self-contained, so no .NET install is needed. Talking to instruments
needs a VISA runtime (Keysight IO Libraries Suite or NI-VISA). Run `PowerSupplyWidget.exe --simulate`
to try it without hardware.

## Features

- **Per-channel floating widgets.** They are borderless, always on top, and kept out of the
  taskbar and Alt+Tab. Drag a widget by any empty area. It snaps to screen edges and remembers
  its position. Widgets without a saved position stack in the bottom-right corner and avoid
  the ones you have placed. The minimize button sends a widget to the tray icon, never to the
  taskbar; left-click the icon to bring it back. Errors appear in a fixed status line, so a widget never changes
  height and stacked widgets can't overlap.
- **State at a glance.** A status rail down the widget's left edge shows the output state: none
  when off, green when on, red when protection has tripped. It stays visible while a
  confirmation or the OVP editor is open. The button says what it will do ("Turn on" /
  "Turn off").
- **Fuse mode, by default.** The supply's over-current protection trips the output off instead
  of regulating current (CC). On connect the app switches supplies to fuse mode
  (`DefaultFuseMode`), except an output that is on and limiting current at that moment, since
  switching would trip it; the widget then says so. Switch modes in the `⋯` menu. When it trips, the widget shows
  **TRIP** with a **Reset** button. Reset switches the output off and clears the protection;
  turning it back on is a separate click, which goes through the OVP check and soft start.
- **OVP editing.** `⋯` → **Over-voltage protection…** opens an editor for the OVP level (Enter or
  click away to apply; setting a level also switches OVP on). Levels at or below the voltage
  setpoint are refused, because they would trip the output at once.
- **OVP is the safety reference.** The widget shows the supply's over-voltage protection
  level. Setting a voltage at or above it, or switching on an output whose setpoint is at or
  above it, asks for confirmation and offers to raise OVP to the voltage + 1 V
  (`OvpMargin`). On supplies whose outputs switch together, the check covers every output.
  When you confirm, the driver programs OVP, waits for the instrument to finish
  (`*OPC?`), reads the level and state back until they match, and lets the protection
  settle. Only then does it change the voltage or the output. If the readback doesn't
  confirm within 1 s, nothing else is sent. Channels without OVP, or with OVP switched off,
  are not guarded.
- **Soft start.** A big voltage step into a capacitive load makes the supply overshoot. On a
  66309D with a 12 V load, a 1 → 12 V step peaked near 13 V and tripped OVP. So voltage
  increases with the output on ramp in 0.25 V steps (`RampStepVolts`, `RampDwellMs`). Switching
  on sets the energized outputs to 0 V, switches on, then ramps them to their setpoints. With ramping the peak was 12.01 V and nothing tripped, even
  with OVP at 12.5 V. A 0 → 12 V ramp takes about 1.5 s. Decreases, and changes while the
  output is off, apply immediately. Choose the step per supply in the widget's `⋯` → **Soft
  start** menu: Off, 0.1, 0.25, 0.5 or 1 V, each labelled with its approximate time to 12 V.
  The choice is remembered per supply. Smaller steps are gentler on the load but slower.
- **Setpoint editing works like a bench supply.** One click selects the value. Type a new one
  (`5`, `3,3`, `250m`, `250 mA`), then press Enter or click elsewhere to apply; Esc cancels.
  ↑/↓ or the mouse wheel step the digit left of the cursor, or 0.1 V / 10 mA when the whole
  value is selected, and apply after a short pause. An edit that hasn't been applied yet is
  shown in accent colour, and an invalid one in red. The wheel only works while editing, so
  scrolling past a widget never changes anything.
- **Tray icon.** The right-click menu lists every discovered channel with a check mark: tick or
  untick to show or hide its widget. The menu stays open, so you can change several at once.
  Choices are remembered for the next start, and "Hide this widget" or Alt+F4 on a widget
  unticks it too. Left-click (or "Show / hide widgets") brings back minimized widgets, or, when
  none are missing, temporarily hides everything. A minimized widget shows as unticked, but is
  back at the next start. A green dot on the icon means at least one output is on. The menu also
  has rescan, the full app, settings and exit.
- **Hand-off to the full app.** Opening it pauses polling and returns the instrument to local
  control. Polling resumes when the full app closes.

## Closing and restarting with the output on

Exiting and starting the widget leave the outputs as they are:

- **On exit** the widget only returns the front panel to local control. Voltage, current, OVP and the
  output switch are not touched, so the output stays on without the widget. If the widget is
  killed instead, it sends nothing at all. The supply's own OVP and fuse keep working either way.
- **On start** (and on *Rescan*) it clears the bus interface and the error queue, configures how
  readings are sampled, and reads the settings back. It never sends a reset, a setpoint or an
  output command.
- **One setting can change on start:** a supply in constant-current mode is switched to fuse mode,
  unless an output is limiting at that moment. That doesn't change the output voltage, but a later
  current peak then trips the output off instead of being limited. Set `DefaultFuseMode` to
  `false` to prevent it.
- **Don't exit during a soft-start ramp.** A ramp that needs more than about 3 s to finish can
  be cut off, which leaves the output at an intermediate, lower voltage.

This follows from the commands the driver sends; it has not been checked with an oscilloscope.

## Local agents (MCP)

Local LLM agents can control the supplies through the running widget. `PowerSupplyWidget.exe --mcp`
is an [MCP](https://modelcontextprotocol.io) server on stdin/stdout, which the agent starts itself:

```powershell
claude mcp add power-supply -- C:\Tools\PowerSupplyWidget.exe --mcp
codex mcp add power-supply -- C:\Tools\PowerSupplyWidget.exe --mcp
```

Other clients take the same command and argument in their MCP configuration. Add `--simulate` to talk
to a widget started with `--simulate`; the simulator runs next to the real widget, with its own
settings. The widget must be running. An agent keeps the exe open, so don't point it at a build
output folder you want to rebuild into.

| Tool | Arguments besides `channel` | |
| --- | --- | --- |
| `get_state` | none, and no `channel` | All supplies: channel ids, limits, setpoints, measurements, OVP, trips |
| `set_voltage` | `volts` | Same range check and soft start as the widget |
| `set_current` | `amps` | Current limit, or trip level in fuse mode |
| `set_output` | `on` | Soft start when switching on; a tripped output needs `clear_protection` first |
| `set_ovp` | `volts` | Lowers at once; raises only with your confirmation |
| `set_limit_mode` | `mode`: `fuse` or `constant_current` | |
| `clear_protection` | – | Switches the output off and clears the trip |
| `set_soft_start` | `step_volts`: 0, 0.1, 0.25, 0.5 or 1 | For the whole supply; 0 = no ramp |
| `set_widget_visible` | `visible` | Remembered, like the tick in the tray menu |
| `rescan` | none, and no `channel` | Reconnects; outputs keep their state |

`channel` is an id from `get_state`, such as `66309D:MY43000000:1`. Each call answers with the
supply's state read back afterwards.

- **Raising OVP always needs a click in the widget**, whether an agent asks for it directly or
  through a voltage or output change. The widget comes up, showing the old and new levels, and
  the agent's call waits. Decline, or don't answer within 45 s, and nothing changes. The confirm button
  is disabled for the first second, so a click meant for something else can't accept it. If the
  supply's state changed so that a different OVP level would be needed, the agent has to ask again.
- Meanwhile other calls still work, so an agent can always switch the output off.
- Agents can't open the full control app, edit the settings or exit the widget.
- The bridge reaches the widget over a named pipe that only your Windows account can open; there is
  no network port. Agent commands are written to the log. Set `AgentAccess` to `false`
  and rescan to switch it off.
- This guards the agent interface, not the computer: an agent that may run any program could
  still click in the widget or talk to the instrument over VISA directly.

Tested with Claude Code on the simulator; Codex and real instruments are not tested yet.

Scripts can skip MCP and use the pipe `\\.\pipe\PowerSupplyWidget.Agent` (simulator:
`PowerSupplyWidget.Agent.Simulation`). Each connection carries one call, as one line of UTF-8 JSON
each way; closing it early cancels the call. The same OVP confirmation applies.

```text
→ {"tool":"set_voltage","arguments":{"channel":"66309D:MY43000000:1","volts":3.3}}
← {"ok":true,"result":{…}}   or   {"ok":false,"error":"…"}
```

## Build & run

Requires the .NET 10 SDK (or newer) and a VISA runtime (Keysight IO Libraries or NI-VISA).

```powershell
dotnet run --project src/PowerSupplyWidget.App                     # real instruments
dotnet run --project src/PowerSupplyWidget.App -- --simulate       # one simulated 66309D
dotnet run --project src/PowerSupplyWidget.App -- --simulate=3     # several, to test layout
dotnet test
dotnet csharpier format .
```

CI (`.github/workflows/ci.yml`) checks formatting, builds with warnings as errors and runs the
tests on every push to `main` and on pull requests. To publish a release, push a version tag:

```powershell
git tag v0.1.0
git push origin v0.1.0     # builds the single-file exe and attaches it to a GitHub release
```

## Settings

Settings live in `%LOCALAPPDATA%\PowerSupplyWidget\settings.json` (tray → *Edit settings…*,
then *Rescan*). A log file sits next to it. With `--simulate`, both are in the `simulation` subfolder.

| Key | Default | Meaning |
| --- | --- | --- |
| `Resources` | `["GPIB?*INSTR"]` | VISA patterns or exact addresses to scan, e.g. `GPIB0::5::INSTR` |
| `OvpMargin` | `1.0` | OVP is raised to the new voltage + this when needed |
| `RampStepVolts` | `0.25` | Default ramp step for supplies without a menu choice; `0` = jump |
| `RampStepBySupply` | – | Per-supply ramp step chosen in the widget menu |
| `RampDwellMs` | `5` | Pause between ramp steps |
| `DefaultFuseMode` | `true` | Switch supplies to fuse mode on connect |
| `AgentAccess` | `true` | Let local agents control the supplies |
| `HiddenWidgets` | `[]` | Channels unticked in the tray menu |
| `PollIntervalMs` | `250` | Pause between polls |
| `PowerLineHz` | `50` | Mains frequency; readings integrate over one mains cycle |
| `FullAppPath` | – | Full control app; asked for on first use |

## Architecture

```text
PowerSupplyWidget.Core      IPowerSupply, IScpiTransport, controller thread, safety policy (no UI, no VISA)
PowerSupplyWidget.Drivers   VISA transport (P/Invoke visa64.dll), Keysight 663xx driver, simulator
PowerSupplyWidget.Agents    MCP server for agents, and the named pipe to the running widget
PowerSupplyWidget.App       WPF (Fluent theme) widgets, tray icon, settings
tests/                      xUnit; drivers tested against a scripted fake SCPI transport
```

- `IPowerSupply` is a small, synchronous driver contract: read all channels, set V/I, output,
  CC/fuse, clear protection. `OutputsCoupled` and `LimitModeCoupled` describe supplies such as
  the 66309, where one switch controls every output.
- `PowerSupplyController` owns one supply on its own thread. It polls and runs queued commands,
  so bus access is never concurrent, and the UI only ever awaits `InvokeAsync`.
- To add a new power supply family, implement `IPowerSupply` plus an
  `IPowerSupplyDriverFactory` that recognizes the `*IDN?` reply, and register it in
  `KnownDrivers`.

## Hardware status

Tested on a 66309D (firmware A.02.04) over an Agilent GPIB adapter, with a capacitive 12 V load:
OVP programming and readback, `VOLT:PROT? MAX` (22 V), soft start (no overshoot, no OVP or
fuse trips), fuse mode, and protection reset. Not yet checked explicitly:

- [ ] Agent commands, and the output during a widget restart (oscilloscope).
- [ ] Output 2 status bits (CV2/CC2, OC2) decode correctly.
- [ ] `OUTP` and `CURR:PROT:STAT` act on both outputs. The driver assumes this, which matches
      the original HP663xxCtrl app.

## Acknowledgements

Based on [HP663xxCtrl](https://github.com/pigrew/HP663xxCtrl) by Nathan Conrad (GPLv3), a
full-featured control app for the HP/Agilent 66309/66311/66319/66321. The 663xx driver here was
rewritten for this project, but its SCPI command set, status-register layout, model handling and
measurement setup follow that work. HP663xxCtrl remains the "full control app" the widget
can open from its menu.
