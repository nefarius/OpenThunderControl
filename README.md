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
- `otc floor` — idle PWM floor plus linear ramp, restore on Ctrl+C / console close
- `otc curve --config <file.json>` — piecewise-linear temperature-to-duty loop
- `--json` on query/set commands via a source-generated `System.Text.Json` context
- NativeAOT / trim analyzers on every build; optional standalone `win-x64` publish

## Limitations

- Windows x64 only for live GPU control. There is no Linux NVAPI equivalent.
- NVAPI fan-cooler structs are the private/partner layout used by ThunderMaster 4.18.0.4 and driver 621.x. A future NVIDIA driver can reject an incompatible struct version.
- Fan Stop uses `ClientFanArbiters*`. Cards that only expose `ClientFanPolicies*` report that Fan Stop is unsupported.
- Do not run ThunderMaster (or another fan controller) at the same time as `otc`.
- This project is not affiliated with NVIDIA, Palit, or ThunderMaster.

## Supported systems / environment

| Component | Supported |
| --- | --- |
| Live GPU control | Windows 10/11 x64, NVIDIA display driver with `nvapi64.dll` in System32 |
| Build / unit tests | .NET 10 SDK on Linux, macOS, or Windows |
| NativeAOT publish | Windows x64 host (`-p:PublishAot=true -r win-x64`) |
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
otc floor --min 35 --ramp-start 60 --ramp-end 80
```

`--hold` and `--duration` restore the previous control state (or `auto` if that snapshot fails) on timeout, Ctrl+C, window close, logoff, or shutdown.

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
otc set <percent> [--gpu <idx>] [--fan <id|all>] [--hold] [--duration <sec>] [--force] [--json]
otc auto [--gpu <idx>] [--fan <id|all>] [--json]
otc fan-stop <on|off> [--gpu <idx>] [--fan <id|all>] [--json]
otc floor --min <pct> [--ramp-start <C>] [--ramp-end <C>] [--max <pct>] [--hysteresis <C>] [--interval <sec>] [--gpu <idx>] [--fan <id|all>]
otc curve --config <path.json> [--interval <sec>] [--gpu <idx>] [--fan <id|all>]
```

Exit codes: `0` success, `64` usage error, `1` runtime/NVAPI error.

## Build instructions

Prerequisites:

- .NET 10 SDK (10.0.102 or later)
- For live testing: Windows 10/11 x64 and an NVIDIA driver that ships `C:\Windows\System32\nvapi64.dll`

```bash
dotnet test tests/OpenThunderControl.Tests/OpenThunderControl.Tests.csproj -c Release
dotnet build OpenThunderControl.slnx -c Release
```

NativeAOT publish must run on Windows (see Installation). Self-contained framework-dependent publish from Linux is not used; `nvapi64.dll` is loaded from System32 at runtime and is never bundled.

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
- CsWin32 (`Microsoft.Windows.CsWin32`) — generated `LoadLibraryEx`, `GetProcAddress`, `FreeLibrary`, `SetConsoleCtrlHandler`
