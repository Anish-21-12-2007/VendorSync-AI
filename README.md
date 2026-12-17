# VendorSync AI

[VendorSync AI repository](https://github.com/Anish-21-12-2007/VendorSync-AI)

Native .NET 10 WPF procurement workspace for Windows. The desktop owns FastAPI, the Node portals and the C++ file watcher. Playwright fills known fields directly from the supplier record. Hindsight retains facts, preferences and portal rules. A local mirror supports offline runs.

## Build and launch

Use Windows x64, .NET 10 SDK, Python 3.12, Node 22 or newer, WebView2 and Visual Studio with Desktop development with C++. From the root in PowerShell, provision the environments on a fresh checkout.

~~~powershell
Set-Location VENDORSYNC_AI
py -3.12 -m venv backend\.venv312
py -3.12 -m venv automation\.venv312
backend\.venv312\Scripts\python.exe -m pip install -r backend\requirements.txt
automation\.venv312\Scripts\python.exe -m pip install -r automation\requirements.txt
automation\.venv312\Scripts\python.exe -m playwright install chromium
backend\.venv312\Scripts\python.exe seed_samples.py
.\native_watcher\build.ps1
Set-Location ..\KYNOVELT
dotnet build -c Release
Set-Location ..
& ".\KYNOVELT\src\KYNOVELT.Desktop\bin\Release\net10.0-windows\KYNOVELT.Desktop.exe"
~~~

The binary retains its internal name for compatibility. No external dashboard or login is required. Use **Settings → Restart services** to restart owned services. Adopted processes keep their own configuration and lifetime. Addresses come from [services.ini](VENDORSYNC_AI/services.ini). Keep IPv4 loopback and select unused ports.

## First run

1. In **Autopilot** choose **Run all three** for Apex, NovaTech and Vertex. Choose **Use hint** for the sample dossier. Voice mode uses the desktop voice engine.
2. Repeat to compare the question counts. The first full run introduces a space in the sample GSTIN to exercise NovaTech validation. Subsequent runs use the learned rule.
3. **Memory & Rules** displays recall, reflection and retention. **Audit & Receipts** opens local confirmations.
4. **Company Dossier → Import Company Dataset** replaces the supplier. **Settings → API Keys & Providers** stores optional keys with Windows DPAPI. See the [operator guide](KYNOVELT/docs/USER_GUIDE.md) for formats and voice setup.

At the default Hindsight endpoint the desktop-managed backend automatically reads only `HINDSIGHT_API_KEY` from `VENDORSYNC_AI/backend/.env` before checking the saved Windows key. Custom endpoints use the explicitly saved key. Keep the file private. Forgetting the vault leaves the local file intact. The isolated desktop benchmark and standard test suite never use this key. Provider settings are stored under %LOCALAPPDATA%\VendorSync AI\providers.dpapi. The supplier mirror, inbox, receipts and CSV are sensitive local files stored without DPAPI. Restrict filesystem access and use synthetic records for demos. Supplying credentials enables transmission to selected providers.

## Verification

See the [verification report and file inventory](KYNOVELT/docs/VENDORSYNC_VERIFICATION.md) for measured results and test prerequisites.

Close the app before rebuilding. Native Windows tests require an unlocked desktop and exclusive foreground input. Optional speech archives, dedicated Calculator tests and symlink privileges have separate prerequisites.

~~~powershell
Set-Location KYNOVELT
dotnet build -c Debug
dotnet build -c Release
dotnet test -c Release --no-build
Set-Location ..\VENDORSYNC_AI
backend\.venv312\Scripts\python.exe -m pytest backend -q
.\native_watcher\build.ps1
backend\.venv312\Scripts\python.exe native_watcher\test_drop.py
~~~

Pytest launches Stage 1, Chromium and human-answer checks. The desktop integration suite uses temporary ports and storage. For a native UI measurement append --isolated-demo --benchmark to the launch command. It uses synthetic hints, runs two sequences, writes .runtime/<id>/benchmark.json and closes. The working set is measured in bytes for WPF only.

With the desktop closed, run the two optional cloud checks from VENDORSYNC_AI. These send synthetic data to a dedicated Hindsight bank named `vendorsync-video-check`. Use the bundled demo dossier and synthetic documents. The commands require free ports and a local Hindsight key. Temporary receipts and test history are verified before cleanup.

~~~powershell
automation\.venv312\Scripts\python.exe test_website\verify_cloud.py
backend\.venv312\Scripts\python.exe native_watcher\test_drop.py --live
~~~

## Enterprise testing website

Open [localhost:3010](http://localhost:3010/) while the desktop runs. The desktop starts [Supplier KYC](http://127.0.0.1:3010/kyc), [Procurement](http://127.0.0.1:3010/procurement) and the [live inspector](http://127.0.0.1:3010/inspector). Change website in services.ini to move the service. Use **Open testing website** for manual testing or **Test KYC** and **Test procurement** for browser automation.

Start from a cold demo for the validation exercise. The procurement run deliberately inserts an extra space when no GSTIN rule is recalled. The site checks it, records the rejection and accepts the corrected retry. Repeat to verify zero questions. Payment terms include net30. The sample purchase order is PO-2026-1042.

Clear Test Submissions removes only the site's attempt history. It preserves the Hindsight mirror, receipts and CSV. The inspector grants local viewers read access to active supplier fields. Keep the site on loopback and use synthetic data. Bank account numbers are masked in submission records. Files are validated in memory and only filenames are logged.

## Preparing a new repository

Run ./Prepare-Source.ps1 from the workspace root to export a timestamped, uncommitted source tree under artifacts. The script avoids the original nested repository and reference folders, rejects large files and initializes an empty Git history without a remote. No API keys, private uploads or downloaded speech weights are needed. Keep the demo dossier synthetic and use the import control for new company data.
