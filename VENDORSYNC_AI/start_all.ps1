# Service ownership belongs to the WPF process.
$ErrorActionPreference = 'Stop'
$desktop = Join-Path $PSScriptRoot '..\VendorSyncAI\src\VendorSyncAI.Desktop\bin\Release\net10.0-windows\VendorSyncAI.Desktop.exe'
if (!(Test-Path -LiteralPath $desktop)) { throw 'Run dotnet build -c Release in VendorSyncAI first.' }
Start-Process -FilePath $desktop -WindowStyle Normal
