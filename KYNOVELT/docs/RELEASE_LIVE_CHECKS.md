# VendorSync AI desktop verification

## Running the checks

Close VendorSync AI through Settings → General → Exit VendorSync AI. Run one mode at a time. The commands assume the repository root, a built Release desktop, an installed Ollama model, a Windows audio output device and installed voice models.

```powershell
$app = (Resolve-Path '.\KYNOVELT\src\KYNOVELT.Desktop\bin\Release\net10.0-windows\KYNOVELT.Desktop.exe').Path
foreach ($mode in @('', '--profiles-only', '--demo-fixtures')) {
    $process = Start-Process -FilePath $app -ArgumentList "--isolated-demo --live-check $mode" -Wait -PassThru
    Get-Content -LiteralPath (Join-Path $env:TEMP "vendorsync-live-$($process.Id).txt")
}
```

Check each report for an END line and any FAIL lines. A clean process exit alone does not prove a successful check. No mode clicks Submit. The desktop uses an isolated local mirror for these runs. Production Hindsight Cloud data, personal browser cookies and the microphone are outside the test.

| Mode | Verification |
| --- | --- |
| Default live check | WPF composer, Ollama, new-chat recall, typed silence, Google Forms, CPU speech recognition, automatic dispatch, playback and output levels |
| Profiles only | Reads the installed Chrome profile list for the named test case. Uses disposable browser directories and a synthetic profile list to check profile changes, public Bing search URLs, query text in titles and Chrome's reported profile path. |
| Demo fixtures | Starts the optional portal and website services. Checks the local website URL and title, nine remembered values and two explicitly selected synthetic attachments. |

The ordinary search command uses Google. A human-verification redirect must remain unverified. The independent Bing check does not establish that Google returned results. To verify an ordinary profile with its own session, allow Chrome's remote debugging connection for the session and review the requested tab.

## Change inventory

These are the source and documentation files edited for the four runtime fixes and the final local model, Chrome and voice work. Paths are relative to the workspace root. Generated build products and test output are excluded.

| Location | Files |
| --- | --- |
| Workspace root | `.gitignore`, `README.md` |
| `KYNOVELT` | `.gitignore` |
| `KYNOVELT/docs` | `USER_GUIDE.md`, `RELEASE_LIVE_CHECKS.md` |
| `KYNOVELT/src/KYNOVELT.Desktop` | `App.xaml.cs`, `BrowserAutopilotView.xaml`, `FormAnswerParser.cs`, `FormPresets.cs`, `HindsightWorkspace.cs`, `HudWorkspace.cs`, `LiveCheck.cs`, `LocalModelHost.cs`, `MainWindow.xaml.cs`, `VendorDeck.xaml`, `VendorDeck.xaml.cs`, `VendorServices.cs`, `WorkspaceViewModel.cs` |
| `KYNOVELT/src/KYNOVELT.Providers` | `ChatCompletions.cs`, `HttpProvider.cs` |
| `KYNOVELT/src/KYNOVELT.Storage` | `HindsightClient.cs` |
| `KYNOVELT/src/KYNOVELT.Tools` | `ChromeFormAutopilot.cs`, `ChromeLauncher.cs`, `ChromeProfiles.cs` |
| `KYNOVELT/src/KYNOVELT.Voice` | `SherpaOnnxEngine.cs`, `VoiceContracts.cs`, `VoiceEngineFactory.cs`, `VoiceSessionCoordinator.cs` |
| `KYNOVELT/tests/KYNOVELT.Desktop.Layout.Tests` | `HudSurfaceLayoutTests.cs` |
| `KYNOVELT/tests/KYNOVELT.Desktop.Tests` | `HindsightAgentTests.cs`, `VendorServicesTests.cs` |
| `KYNOVELT/tests/KYNOVELT.ExecutionProof.Tests` | `OllamaProviderTests.cs` |
