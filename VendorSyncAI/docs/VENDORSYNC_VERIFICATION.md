# VendorSync AI verification

Windows x64 local run on 17 December 2026. The [setup and launch steps](../../README.md) use the same service settings as the desktop.

## Final live verification, 17 December 2026

The Release executable started four healthy services with green indicators. FastAPI on 8000 returned `live_cloud`, the mock portals used 3001 and the test site used 3010. Closing the app stopped the desktop, both Node processes, the watcher and both Python processes. No service listener remained.

The normal managed backend reads the local Hindsight credential automatically at the default destination. The [live verification script](../../VENDORSYNC_AI/test_website/verify_cloud.py) uses a separate cloud bank and temporary storage. It starts with no saved desktop credential, checks the unsigned health response, exercises the signed backend with real Chromium, answers prompts through the human input API using synthetic hints, checks the inspector and validates receipts before temporary data cleanup. The cloud acknowledges retains before indexing completes. The local structured mirror makes newly learned fields and rules immediately available.

| Live flow | Cold questions | Warm questions | Cold validation recoveries |
| --- | --- | --- | --- |
| KYC | 6 | 0 | 0 |
| Procurement | 3 | 0 | 1 |
| Apex, NovaTech, Vertex | 10, 2, 0 | 0, 0, 0 | 0, 1, 0 |

A separate direct Hindsight query against the verification bank returned 14 portal-rule results, 11 mentioning GSTIN. Each row starts with an independent memory reset. KYC selected the GST registration and cancelled cheque. Procurement used the ISO 27001 PDF. The inspector updated on each website success. Ten confirmations matched ten JSON and text receipt pairs and ten CSV rows. Both loopback names returned HTTP 200 on all four routes with zero console errors.

- Release and C++ builds had zero warnings and errors. 1,144 distinct C# tests passed after reruns. The first Notepad handoff lost foreground focus. It passed when the scratch window was focused. Calculator and all 87 voice tests passed. Windows still lacks the symlink privilege required by one test.
- Python passed 22 tests, including two new tests for credential scope and cloud recovery. Both desktop bridge tests passed again on the final build.
- Four native watcher scenarios passed. The JSON and PDF notifications took 208.8 and 221.8 microseconds respectively. Both cloud ingest requests returned HTTP 200. These timings measure local detection only.
- Windows reported one input, one output and five enabled SAPI voices. The Release voice module synthesized and played a 92,398-byte WAV. Recorded speech fixtures covered Whisper and Parakeet. Physical microphone speech was not tested.
- Assistant showed ChatGPT plan disconnected. The sample runs used local deterministic mapping with live Hindsight. They require no Assistant sign-in.
- Fifteen paired Chromium reads per page gave identical payloads. A single DOM snapshot reduced median read latency on KYC from 15.50 to 1.07 ms, procurement from 7.14 to 0.82 ms, Apex from 10.24 to 0.91 ms, NovaTech from 4.54 to 0.69 ms and Vertex from 4.39 to 0.64 ms. The locator fallback remains available. No external agent code or dependencies were imported.

The final additions include `VENDORSYNC_AI/seed_samples.py` and `VENDORSYNC_AI/test_website/verify_cloud.py`. The sample generator creates two local supplier JSON files and five marked compliance fixtures. See the [recording checklist](../../VENDORSYNC_AI/DEMO.md).

## Earlier offline baseline

| Check | Result |
| --- | --- |
| .NET 10 Debug and Release | Both built with 0 warnings and 0 errors |
| C++17 watcher | Clean MSVC build, 0 warnings and 0 errors |
| Dashboard | Production build passed |
| .NET Release suite | 1,141 passed, 0 failed, 4 skipped |
| Native desktop | 469 passed, 1 opt-in Calculator skip. Calculator passed separately |
| Layout | 33 passed |
| Execution | 554 passed, 1 skipped because Windows denied symbolic link creation (1314) |
| Voice | 85 passed, 2 model fixture skips. All 87 passed with the official Whisper and Parakeet fixtures. |
| Python | 20 passed, including Stage 1, Playwright, human input and website checks |
| Native watcher | 4 scenarios passed in one test script. Startup rescan, live JSON, live PDF, forced overflow rescan |

Across the full and supplementary runs, 1,144 distinct C# tests passed, none failed and one remained skipped. The two desktop bridge tests passed again after the last backend changes. Counts above include each bridge test once. The symbolic link check requires permission to create a file symlink. No Windows security settings were changed.

## Earlier offline end-to-end evidence

| Run | Cold questions | Warm questions | Cold rejections recovered | Warm rejections recovered | Confirmations |
| --- | ---: | ---: | ---: | ---: | ---: |
| Desktop, Apex → NovaTech → Vertex | 12 (10, 2, 0) | 0 | 1 | 0 | 6 |
| Website procurement | 3 | 0 | 1 | 0 | 2 |
| Website KYC | 5 | 0 | 0 | 0 | 2 |

The Release desktop benchmark used an isolated demo and measured the WPF working set at 207,036,416 bytes idle and 279,973,888 bytes peak. All four owned children exited and released the service ports. The desktop's six confirmations produced six receipts and matching CSV entries.

The website exercise used a separate Chromium inspector. KYC, procurement and inspector returned HTTP 200. Desktop and mobile layouts passed without console errors. Hints answered the missing-field prompts through the answer API. The first procurement attempt included a space in the GSTIN. The runner learned the correction and retried successfully. Four successful test submissions produced four JSON receipts, four text summaries and four CSV records. The inspector showed validation results, confirmation codes and uploaded filenames. It reflected the replacement dataset and cleared test history while keeping audit records. Direct malformed requests and invalid PDF content were rejected.

The runs used local Hindsight storage and synthetic records. Live cloud credentials and a physical microphone were outside the automated checks. The testing website exposes active dossier fields to local viewers. Use demo records for shared demonstrations.

## File inventory

The workspace has an existing nested Git repository for the desktop. The local export initializes a separate repository with no commits or remote. The export uses the top-level README and excludes private uploads, secrets, reference folders, speech models and build output.

### Workspace and services

- `README.md`
- `.gitignore`
- `Prepare-Source.ps1`
- `VENDORSYNC_AI/compliance.py`
- `VENDORSYNC_AI/DEMO.md`
- `VENDORSYNC_AI/pytest.ini`
- `VENDORSYNC_AI/services.ini`
- `VENDORSYNC_AI/services.py`
- `VENDORSYNC_AI/start_all.ps1`
- `VENDORSYNC_AI/test_stack.py`
- `VENDORSYNC_AI/automation/agent_runner.py`
- `VENDORSYNC_AI/automation/backend_hil.py`
- `VENDORSYNC_AI/automation/test_hil.py`
- `VENDORSYNC_AI/automation/test_live_demo.py`
- `VENDORSYNC_AI/backend/config.py`
- `VENDORSYNC_AI/backend/hindsight_memory.py`
- `VENDORSYNC_AI/backend/ingest.py`
- `VENDORSYNC_AI/backend/llm_adapter.py`
- `VENDORSYNC_AI/backend/main.py`
- `VENDORSYNC_AI/backend/mapper.py`
- `VENDORSYNC_AI/backend/models.py`
- `VENDORSYNC_AI/backend/receipts.py`
- `VENDORSYNC_AI/backend/runs.py`
- `VENDORSYNC_AI/backend/test_enterprise.py`
- `VENDORSYNC_AI/backend/test_stage1.py`
- `VENDORSYNC_AI/dashboard/tsconfig.json`
- `VENDORSYNC_AI/dashboard/vite.config.ts`
- `VENDORSYNC_AI/dashboard/src/App.tsx`
- `VENDORSYNC_AI/dashboard/src/services.ts`
- `VENDORSYNC_AI/dashboard/src/components/CompanyDossierPanel.tsx`
- `VENDORSYNC_AI/dashboard/src/components/HeaderBar.tsx`
- `VENDORSYNC_AI/dashboard/src/components/MemoryStreamPanel.tsx`
- `VENDORSYNC_AI/portals/server.js`
- `VENDORSYNC_AI/portals/templates.js`
- `VENDORSYNC_AI/data/company_dossier.json`
- `VENDORSYNC_AI/native_watcher/test_drop.py`
- `VENDORSYNC_AI/native_watcher/watcher.cpp`
- `VENDORSYNC_AI/test_website/app.mjs`
- `VENDORSYNC_AI/test_website/index.html`
- `VENDORSYNC_AI/test_website/rules.mjs`
- `VENDORSYNC_AI/test_website/server.mjs`
- `VENDORSYNC_AI/test_website/style.css`
- `VENDORSYNC_AI/test_website/verify.py`

### Desktop, tests and documentation

- `VendorSyncAI/AGENTS.md`
- `VendorSyncAI/README.md`
- `VendorSyncAI/docs/USER_GUIDE.md`
- `VendorSyncAI/docs/VENDORSYNC_VERIFICATION.md`
- `VendorSyncAI/src/VendorSyncAI.Core/AgentExecution.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/App.xaml.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/Assets/VendorSync.ico`
- `VendorSyncAI/src/VendorSyncAI.Desktop/BackgroundWorkspace.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ChatGptWorkspace.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ChatView.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ChatView.xaml.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/CodexWorkspace.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ComputerUseAuraWindow.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ComputerUseBadgeWindow.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/DesktopCoordinateInput.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/DesktopLaunchVerification.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/DesktopMonitorCapture.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/DesktopOperations.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/DesktopTarget.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/DesktopWindowNavigation.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/GraphicalAccessibility.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/GraphicalPracticeWindow.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/GraphicalPracticeWindow.xaml.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/GraphicalView.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/GraphicalWindows.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/GraphicalWorkspace.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/HudWorkspace.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/InspectorView.xaml.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/VendorSyncAI.Desktop.csproj`
- `VendorSyncAI/src/VendorSyncAI.Desktop/MainWindow.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/MainWindow.xaml.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/Models.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ProjectPagePreviewWindow.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ProjectPageRenderer.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ProjectsView.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/RecordingTool.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/ScreenRecorder.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/SettingsView.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/SettingsView.xaml.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/StartupRegistration.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/Themes/Controls.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/Themes/Dark.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/Themes/Light.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/VendorDeck.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/VendorDeck.xaml.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/VendorServices.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/VendorWorkspace.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/VisionWorkspace.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/VoiceModePanel.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/VoiceModeWindow.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/WebHud/ai-core/index.html`
- `VendorSyncAI/src/VendorSyncAI.Desktop/WebHud/monaco/index.html`
- `VendorSyncAI/src/VendorSyncAI.Desktop/WebHud/xterm/index.html`
- `VendorSyncAI/src/VendorSyncAI.Desktop/Win32GlobalShortcutHost.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/Win32TrayHost.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/WorkWindow.xaml`
- `VendorSyncAI/src/VendorSyncAI.Desktop/WorkWorkspace.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/WorkspacePersistence.cs`
- `VendorSyncAI/src/VendorSyncAI.Desktop/WorkspaceViewModel.cs`
- `VendorSyncAI/src/VendorSyncAI.Providers/AgentRouterDiagnostics.cs`
- `VendorSyncAI/src/VendorSyncAI.Providers/ChatGptDiagnostics.cs`
- `VendorSyncAI/src/VendorSyncAI.Providers/ChatGptLoopback.cs`
- `VendorSyncAI/src/VendorSyncAI.Providers/ChatGptOAuth.cs`
- `VendorSyncAI/src/VendorSyncAI.Providers/HttpProvider.cs`
- `VendorSyncAI/src/VendorSyncAI.Providers/OpenAiAudioTranscription.cs`
- `VendorSyncAI/src/VendorSyncAI.Providers/ProviderSettings.cs`
- `VendorSyncAI/src/VendorSyncAI.Providers/ResponsesProvider.cs`
- `VendorSyncAI/src/VendorSyncAI.Tools/CodexAppServer.cs`
- `VendorSyncAI/src/VendorSyncAI.Tools/CodexRpc.cs`
- `VendorSyncAI/src/VendorSyncAI.Tools/ExplorerLaunch.cs`
- `VendorSyncAI/src/VendorSyncAI.Tools/GraphicalTool.cs`
- `VendorSyncAI/src/VendorSyncAI.Tools/ProjectDetector.cs`
- `VendorSyncAI/src/VendorSyncAI.Tools/ProjectEditor.cs`
- `VendorSyncAI/src/VendorSyncAI.Tools/TerminalTool.cs`
- `VendorSyncAI/src/VendorSyncAI.Tools/VisionTools.cs`
- `VendorSyncAI/tests/VendorSyncAI.Desktop.Layout.Tests/DesignPreviews.cs`
- `VendorSyncAI/tests/VendorSyncAI.Desktop.Layout.Tests/HudSurfaceLayoutTests.cs`
- `VendorSyncAI/tests/VendorSyncAI.Desktop.Tests/DesktopObjectiveVisionTests.cs`
- `VendorSyncAI/tests/VendorSyncAI.Desktop.Tests/FullAccessRegressionTests.cs`
- `VendorSyncAI/tests/VendorSyncAI.Desktop.Tests/GraphicalWorkspaceTests.cs`
- `VendorSyncAI/tests/VendorSyncAI.Desktop.Tests/NativeRecordingTests.cs`
- `VendorSyncAI/tests/VendorSyncAI.Desktop.Tests/UnifiedExecutionTests.cs`
- `VendorSyncAI/tests/VendorSyncAI.Desktop.Tests/VendorServicesTests.cs`
- `VendorSyncAI/tests/VendorSyncAI.ExecutionProof.Tests/ChatGptAccountTests.cs`
