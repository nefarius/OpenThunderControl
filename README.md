# OpenThunderControl (`otc`)

A NativeAOT-ready .NET 10 CLI that sets NVIDIA GeForce/RTX fan duty, automatic control, and Fan Stop through `nvapi64.dll`. No custom kernel driver, no board-partner GUI, and no third-party runtime packages.

## About

Palit ThunderMaster 4.18 talks to this Palit GameRock RTX 3090 (and other NVIDIA GPUs) exclusively through NVIDIA's `nvapi_QueryInterface` fan-cooler endpoints. OpenThunderControl uses the same Windows NVAPI surface:

- `NvAPI_GPU_ClientFanCoolersGetInfo` / `GetStatus` / `GetControl` / `SetControl`
- `NvAPI_GPU_ClientFanArbitersGetControl` / `SetControl` for zero-RPM Fan Stop

The library is split from the CLI so the same controller can be reused. Hardware commands require a Windows NVIDIA display driver. Unit tests and curve math run on Linux, macOS, and Windows.

## Features

- `otc status` — GPU name, PCI IDs, core temperature, per-fan RPM/duty/mode/Fan Stop
- `otc set <percent>` — manual duty, optional `--hold` / `--duration` with automatic restore
- `otc auto` — restore hardware automatic fan control
- `otc fan-stop on|off` — enable or disable zero-RPM Fan Stop
- `otc floor` — idle PWM floor plus linear ramp, restore on Ctrl+C / console close. With no curve flags this is the balanced profile: 35% below 45°C, linear ramp to 100% at 80°C, 83°C emergency, 2°C hysteresis
- `otc curve --config <file.json>` — piecewise-linear temperature-to-duty loop
- `otc run` — run a service config in the foreground
- `otc service install|uninstall|start|stop|status` — Windows service (delayed auto-start, LocalSystem) that applies the config and restores automatic control on stop or shutdown
- `--json` on query/set commands via a source-generated `System.Text.Json` context
- NativeAOT / trim analyzers on every build; optional standalone `win-x64` publish

## Limitations

- Windows x64 only for live GPU control. There is no Linux NVAPI equivalent.
- NVAPI fan-cooler structs are the private/partner layout used by ThunderMaster 4.18.0.4 and driver 621.x. A future NVIDIA driver can reject an incompatible struct version.
- Fan Stop uses `ClientFanArbiters*`. Cards that only expose `ClientFanPolicies*` report that Fan Stop is unsupported.
- `set`, `auto`, `fan-stop`, `floor`, `curve`, `run`, and the Windows service refuse to start while Palit ThunderMaster (`ThPanel.exe`) is running. `--allow-thundermaster` skips that check. `otc run` and the Windows service also honor `"allowThunderMaster": true` in the service config. `set`, `auto`, `fan-stop`, `floor`, and `curve` do not. CLI writers (`set`, `auto`, `fan-stop`, `floor`, `curve`, and `run`) also refuse to start while another `otc` writer holds the fan lock. The Windows service waits for that lock. Its Service Control Manager status can be Running while the worker is still waiting, so Running does not mean the curve has been applied. `otc status` stays read-only. Other fan-control programs are not detected and can still change the same fans.
- The Windows service runs as LocalSystem and is the supported way to keep the curve across logoff and shutdown. A console `otc floor` / `otc run` does not receive those control events.
- This project is not affiliated with NVIDIA, Palit, or ThunderMaster.

## Supported systems / environment

| Component | Supported |
| --- | --- |
| Live GPU control | Windows 10/11 x64, NVIDIA display driver with `nvapi64.dll` in System32 |
| Build / unit tests | .NET 10 SDK on Linux, macOS, or Windows |
| NativeAOT publish | Windows x64 host (`-p:PublishAot=true -r win-x64`) |
| Windows service | Windows 10/11 x64, elevated install, LocalSystem, delayed auto-start |
| Architecture | x64 only (`nvapi64.dll`) |
| GPU class | Discrete NVIDIA GPUs that implement Client Fan Coolers (Turing and later in practice) |

Unsupported:

- 32-bit Windows, ARM64 Windows, TCC/compute-only SKUs without a fan, and laptop dual-fan layouts that NVIDIA does not expose through Client Fan Coolers
- Setting fan duty from the Linux host of a VFIO VM — run `otc` inside the guest that owns the GPU

## Quick start

Copy a published `otc.exe` into a Windows guest that has the NVIDIA driver, then:

```powershell
otc status
otc set 60 --duration 10
otc auto
otc fan-stop off
otc floor
otc service install
```

`otc floor` with no curve flags uses the balanced profile. Pass `--min` and the other curve flags to keep the older 60–80°C ramp.

## Windows service

Install from an elevated shell by running the published NativeAOT `otc.exe`. `dotnet` and framework-dependent launches are rejected: the service image is only that executable, so the runtime files beside a normal build are not installed. This copies `otc.exe` to `%ProgramFiles%\OpenThunderControl\otc.exe`, seeds `%ProgramData%\OpenThunderControl\config.json` when that file is absent, and registers the `OpenThunderControl` service (delayed auto-start, restart after 5s / 15s / 30s). An existing registration is rejected before any file is replaced. `--config` must already exist; omitting it seeds the balanced default. The config is written only after service registration succeeds. A failed registration is removed again.

```powershell
otc service install
otc service status
otc service stop
otc service uninstall
```

| Path | Role |
| --- | --- |
| `%ProgramFiles%\OpenThunderControl\otc.exe` | Service binary |
| `%ProgramData%\OpenThunderControl\config.json` | Active curve. Created from the balanced default, or from `--config`, unless the file already exists. Install limits this directory to SYSTEM and Administrators |
| `%ProgramData%\OpenThunderControl\otc.log` | Log, rotated to `otc.log.1` at 1 MiB |

`--reset-config` replaces the seeded config and gives that directory and file to SYSTEM and Administrators. An existing config is rejected when another identity owns it or can change it, unless `--reset-config` replaces it. A read-only grant does not count as write access. `--no-start` registers the service without starting it and does not check for ThunderMaster. A start, including the one install performs without `--no-start`, fails while `ThPanel.exe` is running unless `--allow-thundermaster` is set or the config sets `allowThunderMaster`. The flag applies only to that start and is not written into the service config. A later automatic or recovery start still uses the saved `allowThunderMaster` value. A worker that stops because ThunderMaster is running tries to clear the restart actions for that stop. A separate process puts the previous actions back after that stop is published, and only if they are still cleared when it checks. `--purge` on uninstall also deletes the ProgramData directory. When the service registration is already gone, a readable markerless `fan-restore.unverified` file is kept. The config is kept otherwise.

### Curve

- The seeded curve is 35% from idle through 45°C, linear to 100% at 80°C, 100% at 83°C, 2°C hysteresis, and Fan Stop off. `examples/service-config.json` is the same document.

### Normal stop

- `otc run` applies that file in the foreground and restores the previous policy on Ctrl+C or console close.
- Service stop and shutdown set the selected coolers back to automatic control, including level 0, even when this run did not rewrite a duty that was already manual.
- A clean stop reports exit code 0 and does not restart. A stop that leaves the pending marker because automatic control was not confirmed reports exit code 1, including a stop requested directly from the Service Control Manager. If deleting the restore marker fails after that confirmation, the marker stays and the service still reports exit code 0.

### Interrupted commands

- `otc service stop` disables the service for 30 seconds, the longest restart delay, and then restores the start type it found, so a restart queued by an earlier failure cannot undo the stop.
- Install, stop, and uninstall take the same lock file in the install directory for the start-type update and for removing or replacing the installed files. That directory is limited to SYSTEM and Administrators, plus read and execute for Users, including when it already exists. A standard user cannot create the lock file, and the lock file itself is not readable by Users. One command cannot save another's temporary disabled state over a manual or disabled start type, and uninstall cannot delete a binary or config that a later install has already registered.
- If stop is killed during the wait, the service stays disabled until its previous start type is set again.
- A failed uninstall waits the same 30 seconds before restoring that start type.

### Failed restoration

- A failed stop reports a nonzero exit code. Restart actions are 5s, 15s, and 30s, and the failure counter resets after one day. A stop because ThunderMaster is running reports that nonzero code too. The service tries to clear the restart actions before that stop is published. A separate process then tries to write the previous actions back, after the stop is published, and only if the live policy is still the cleared one when it checks. The Service Control Manager has no compare-and-swap, so that check is best-effort: a recovery policy an administrator edits between the check and the write can be overwritten. Neither change is guaranteed. The previous actions are saved first, with an id for that refusal. The release process applies only the saved copy that carries its own id, so a later refusal is released by its own process. If that write-back does not finish, the next launch applies the saved copy under the same check. If either change fails, that failure is in the service log; check the log and `sc.exe qfailure OpenThunderControl`. Other failures still restart. `otc service start` still returns when the Service Control Manager accepts the start. Recovery actions apply to a failure as well as to a crash only after Windows has been restarted; until that restart, Windows queues them for a process crash only.
- The service records each captured GPU's PCI identity, and the selected cooler, when a fan session opens. Recording the only card with that identity again, at a new index, replaces the old index. If two indexes with that identity are already recorded, capturing one card at a new index keeps both old indexes and adds the new one, so the marker can name more indexes than cards that are present. A recorded index is kept when that card disappears, and the marker stays while fewer cards with that identity are present than indexes were recorded. A captured card cannot be told apart from a different card with the same PCI identity. That includes a card that was never recorded, and a recorded card whose index was replaced because a different card with the same identity was captured alone later. Confirmation can then succeed while the earlier card is absent. A later edit to `config.json` does not move or clear that obligation. An older marker entry with no PCI identity is confirmed only when a single GPU is present at that index. That check counts every enumerated GPU. Fan control is read only for a GPU the marker names.
- A recorded cooler that is not automatic blocks the command. `otc auto` clears that block only when it leaves those recorded coolers automatic.
- An unreadable marker or an unreadable confirmation record stops the command before any hardware check. `otc auto` does not fix either of those.
- After the recorded coolers are confirmed, the command stores that confirmation and removes the marker. A later stop or uninstall accepts it even when the service's last exit code is still 1. Exit code 1 with neither a marker nor a confirmation still refuses, because those coolers were never recorded. That refusal is kept in `fan-restore.unverified`. A later stop that does not exit 0, including a ThunderMaster refusal, leaves the file in place.
- A marker entry that does not name a GPU is never confirmed, and no command removes it. Stop and uninstall keep refusing while `fan-restore.pending` contains that entry. `otc service stop` reports that failure, keeps the service disabled for 30 seconds, and then restores the previous start type. A queued recovery restart can launch after that. Disable the service first and leave it disabled until the marker file is gone. `sc.exe stop` can return while the state is still `STOP_PENDING`. Query until `STATE` is `STOPPED` before `otc auto`. Until then the service can still hold the fan-writer lock, and `otc auto` fails.

  ```bat
  sc.exe config OpenThunderControl start= disabled
  sc.exe stop OpenThunderControl
  sc.exe query OpenThunderControl
  ```

  Repeat the query until `STATE` is `STOPPED`. If it does not reach `STOPPED`, leave the start type disabled and leave the marker in place. Then run `otc auto`. `otc auto` refuses while `ThPanel.exe` is running unless `--allow-thundermaster` is set. That option does not bypass the fan-writer lock, and recorded coolers still have to be automatic before the marker is removed. `otc auto` restores only the GPUs it can enumerate and does not read the marker. Before deleting the marker, open `fan-restore.pending` and confirm that every GPU it names appears in `otc status` with all fans in automatic mode. If a named GPU is disconnected or not automatic, keep the marker and the disabled start type. Delete the marker only when `otc auto` exits 0 and that check passes. If `otc auto` fails, leave the start type disabled and leave the marker in place.

  Run this in an elevated Command Prompt (`cmd.exe`). PowerShell rejects `&&` in 5.1 and resolves `del` differently in 7:

  ```bat
  otc auto && del /f /q "%ProgramData%\OpenThunderControl\fan-restore.pending" && sc.exe config OpenThunderControl start= delayed-auto
  ```

  `otc auto` puts the enumerated fans back into automatic control. Deleting the marker discards the unnamed capture, including a card that is not enumerated now. A restart before that delete can write a new marker for the active curve, and the delete removes that record too. The last command restores the delayed auto-start used by an install, and it runs only after that delete succeeds. With the marker already gone and no confirmation record present, stop and uninstall refuse when the last exit code is 1, or when `fan-restore.unverified` is present and the exit code is another nonzero value. Exit code 0 lets both commands proceed and removes a leftover `fan-restore.unverified` file from an older service that cannot delete it. A confirmation record also lets both commands proceed. A nonzero stop that still leaves that file is reported as exit code 1, so an older CLI refuses too.
- If the service registration is already gone, there is no worker exit code to observe. Uninstall does not treat that as exit code 0 and does not remove a readable markerless `fan-restore.unverified` file. A pending marker is still confirmed or refused. Confirming that marker clears `fan-restore.unverified` even without `--purge`. An unreadable marker, confirmation record, or unverified record still stops the command. Otherwise uninstall continues and leaves the markerless file in place. `--purge` still deletes the rest of the ProgramData directory, and it leaves that readable file rather than settling the obligation. A `fan-restore.settled` file that is also present stays with it.
- A cooler id that matches no cooler fails startup before a marker is written. A startup failure that never opened a fan session can still be uninstalled when `fan-restore.unverified` is absent. Cancellation before that session clears an earlier marker only when it can take the fan-writer lock and every named cooler is already automatic. An unconfirmed marker stays in place. That cancellation does not remove `fan-restore.unverified` while the marker stays. An unreadable confirmation record also keeps that refusal.

`otc service run` is the Service Control Manager entry point. Do not start it from a normal console.

`--hold` and `--duration` restore is **best-effort**, not guaranteed. On timeout, Ctrl+C, or console close, `otc` tries to write the captured policy back and falls back to hardware `auto` if that snapshot write fails. Incomplete restore is reported on stderr and exits `1`.

Windows does not deliver `CTRL_LOGOFF_EVENT` or `CTRL_SHUTDOWN_EVENT` to this console process; those control events are service-only. Logoff and shutdown therefore may terminate `otc` without a restore notification.

## Installation

### Standalone NativeAOT executable (no .NET runtime)

Publish on Windows:

```powershell
dotnet publish src/OpenThunderControl/OpenThunderControl.csproj -c Release -r win-x64 -p:PublishAot=true -o artifacts/win-x64
```

Copy `artifacts/win-x64/otc.exe` to the target machine.

### .NET global tool

```powershell
dotnet pack src/OpenThunderControl/OpenThunderControl.csproj -c Release -o artifacts/nupkg
dotnet tool install --global --add-source artifacts/nupkg OpenThunderControl
```

## Usage

```text
otc status [--gpu <idx>] [--json] [--no-color]
otc set <percent> [--gpu <idx>] [--fan <id|all>] [--hold] [--duration <sec>] [--force] [--allow-thundermaster] [--json]
otc auto [--gpu <idx>] [--fan <id|all>] [--allow-thundermaster] [--json]
otc fan-stop <on|off> [--gpu <idx>] [--fan <id|all>] [--allow-thundermaster] [--json]
otc floor [--min <pct>] [--ramp-start <C>] [--ramp-end <C>] [--max <pct>] [--hysteresis <C>] [--interval <sec>] [--gpu <idx>] [--fan <id|all>] [--allow-thundermaster]
otc curve --config <path.json> [--interval <sec>] [--gpu <idx>] [--fan <id|all>] [--allow-thundermaster]
otc run [--config <path.json>] [--allow-thundermaster]
otc service install [--config <path.json>] [--no-start] [--reset-config] [--allow-thundermaster]
otc service uninstall [--purge]
otc service start [--allow-thundermaster]
otc service stop
otc service status [--json]
```

Exit codes: `0` success, `64` usage error, `1` runtime/NVAPI error.

## Build instructions

Prerequisites for managed build and unit tests:

- .NET 10 SDK (10.0.102 or later)
- For live testing: Windows 10/11 x64 and an NVIDIA driver that ships `C:\Windows\System32\nvapi64.dll`

```bash
dotnet test tests/OpenThunderControl.Tests/OpenThunderControl.Tests.csproj -c Release
dotnet build OpenThunderControl.slnx -c Release
```

GitHub Actions runs the Release tests and the NativeAOT `win-x64` publish on the `windows-2025` runner. The published `otc.exe` is uploaded as the `otc-win-x64` artifact.

### NativeAOT publish prerequisites (Windows)

`dotnet test` / `dotnet build` do not need a C++ toolchain. NativeAOT publish (`-p:PublishAot=true -r win-x64`) must run on Windows x64 and requires a native linker:

- Visual Studio 2022 17.8 or later, Visual Studio 2026 18.0 or later, or the matching **Build Tools** SKU
- Workload: **Desktop development with C++**, installed with all default components
- Default components used for this project: MSVC v143 (VS 2022) or later x64/x86 build tools, and a Windows 10 SDK or Windows 11 SDK

See Installation for the publish command. `nvapi64.dll` is loaded from System32 at runtime and is never bundled.

## Support policy

The issue tracker is for defects and concrete, reproducible NVAPI layout mismatches on a named GPU + driver version. It is not a help desk for overclocking, thermal paste, or case airflow.

Include `otc status --json`, `nvidia-smi -q`, GPU model, and driver version with any fan-control failure report.

## Licensing and legal

MIT. See [LICENSE](LICENSE).

NVIDIA, GeForce, RTX, and NVAPI are trademarks of NVIDIA Corporation. Palit and ThunderMaster are trademarks of Palit Microsystems Ltd. This project is an independent NVAPI client and is not endorsed by either company.

## Sources and credits

- ThunderMaster 4.18.0.4 (`ThPanel.exe`) — confirmed `nvapi_QueryInterface` IDs and struct sizes `0x62C` / `0x6A8` / `0x5AC` / `0x524` / `0x124`
- [LibreHardwareMonitor NvApi.cs](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor/blob/master/LibreHardwareMonitorLib/Interop/NvApi.cs) — Client Fan Coolers field layout
- [NvAPIWrapper PrivateFanCoolersInfoV1](https://github.com/falahati/NvAPIWrapper) — Client Fan Coolers info entries
- NVIDIA NVAPI / `nvapi64.dll` — runtime dispatch only; no NVIDIA SDK redistributable is included
- CsWin32 (`Microsoft.Windows.CsWin32`) — generated `LoadLibraryEx`, `GetProcAddress`, `FreeLibrary`, `SetConsoleCtrlHandler`, and Service Control Manager calls
