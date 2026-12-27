# PC Vision — Phase 1 starter

Windows 11 local monitoring prototype. This first milestone provides a .NET 10 local API and a React dashboard.

## Included
- CPU total utilization (Windows system times)
- Physical memory totals/used/available
- Network adapter rates (aggregate; bytes/sec)
- Disk volume capacity/free space
- Top processes by working set, with best-effort CPU percentage
- GPU and hardware inventory detection (best effort; not GPU utilization)

## Requirements
- Windows 11 x64
- .NET 10 SDK
- Node.js LTS (npm)
- PowerShell 5.1 or PowerShell 7

## 1. Check environment
Open PowerShell in this folder and run:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\scripts\Check-Environment.ps1
```

The script only reads system information and checks installed tools.

## 2. Start the backend
In PowerShell window 1:

```powershell
cd backend\PCVision.Api
dotnet restore
dotnet run
```

The API listens on `http://127.0.0.1:5088`. Open `http://127.0.0.1:5088/api/health` to verify.

## 3. Start the dashboard
In PowerShell window 2:

```powershell
cd frontend
npm install
npm run dev
```

Open the Vite URL printed in the terminal (normally `http://localhost:5173`).

## 4. First phase acceptance
1. `/api/health` returns `{"status":"ok"}`.
2. Dashboard shows CPU, memory, disk, network and process data.
3. CPU/network charts update about once per second.
4. Compare CPU and memory with Task Manager; small differences are expected because sampling windows and definitions differ.
5. Run `ipconfig /all` and compare adapter addresses.
6. Confirm no external listening address: API binds only to `127.0.0.1`.
7. Leave it running for 30 minutes and check that it remains responsive.

## Important limitations
- This is a development prototype, not yet a signed installer or a Windows service.
- GPU is inventory-only in this first starter; utilization/VRAM/temperature require vendor-specific adapters.
- Disk metrics currently describe volume capacity, not per-process file I/O.
- Network rate is aggregate per active adapter, not per-process traffic attribution.
- Process CPU is best-effort and may be blank on the first sample.
- The API is loopback-only and intended for local development. Do not change it to `0.0.0.0`.
- Do not run as Administrator unless a later feature specifically requires it.

## Next engineering milestone
Wrap the dashboard and backend into a Tauri 2 desktop application, add a secure local IPC/authentication boundary, then add GPU vendor adapters, ETW and per-process network attribution.
