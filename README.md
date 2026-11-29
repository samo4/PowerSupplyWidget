# Power Supply Widget

Small always-on-top Windows widgets for bench power supplies: one card per output channel, with
the measured voltage and current, a current sparkline, setpoints, and the output switch. It lives
in the notification area. A larger control app can be opened from the menu when you need more
settings.

Proof of concept. The first driver covers the HP / Agilent / Keysight 663xxB/D family (66309D,
66319D, 66311B, …) over VISA (GPIB, USB, LAN).

## Features

- **Per-channel floating widgets.** They are borderless, always on top, and kept out of the
  taskbar and Alt+Tab. Drag a widget by any empty area. It snaps to screen edges and remembers
  its position.
- **Fuse mode.** The supply's over-current protection trips the output off instead of
  regulating current (CC). Switch modes in the `⋯` menu. When it trips, the widget shows
  **TRIP** with a **Reset** button.
- **Safe-voltage guard.** Raising a setpoint above 3.3 V, or switching on an output whose
  setpoint is above 3.3 V, asks for confirmation first. On supplies whose outputs switch
  together, the check covers every output.
- **Tray icon.** Left-click shows or hides all widgets. A green dot means at least one output
  is on. The right-click menu offers rescan, the full app, settings and exit.
- **Hand-off to the full app.** Opening it pauses polling and returns the instrument to local
  control. Polling resumes when the full app closes.

## Build & run

Requires the .NET 10 SDK (or newer) and a VISA runtime (Keysight IO Libraries or NI-VISA).

```powershell
dotnet run --project src/PowerSupplyWidget.App                     # real instruments
dotnet run --project src/PowerSupplyWidget.App -- --simulate       # one simulated 66309D
dotnet run --project src/PowerSupplyWidget.App -- --simulate=3     # several, to test layout
dotnet test
dotnet csharpier format .
```

## Settings

Settings live in `%LOCALAPPDATA%\PowerSupplyWidget\settings.json` (tray → *Edit settings…*,
then *Rescan*). A log file sits next to it.

| Key | Default | Meaning |
| --- | --- | --- |
| `SafeVoltage` | `3.3` | Setpoints above this need confirmation |
| `ConfirmOutputOnAboveSafeVoltage` | `true` | Also confirm switching on above it |
| `Resources` | `["GPIB?*INSTR"]` | VISA patterns or exact addresses to scan, e.g. `GPIB0::5::INSTR` |
| `PollIntervalMs` | `250` | Pause between polls |
| `PowerLineHz` | `50` | Mains frequency; readings integrate over one mains cycle |
| `FullAppPath` | – | Full control app; asked for on first use |

## Architecture

```text
PowerSupplyWidget.Core      IPowerSupply, IScpiTransport, controller thread, safety policy (no UI, no VISA)
PowerSupplyWidget.Drivers   VISA transport (P/Invoke visa64.dll), Keysight 663xx driver, simulator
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

## To verify on hardware

The 66309D was not reachable while this was written. Check the following before trusting it:

- [ ] Output 2 status bits (CV2/CC2, OC2) decode correctly.
- [ ] `OUTP` switches both outputs and `CURR:PROT:STAT` applies to both. The driver assumes
      this, which matches the original HP663xxCtrl app.
- [ ] Poll timing: about 150 ms per cycle for both outputs.
