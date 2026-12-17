# Service ownership belongs to the WPF process.
$ErrorActionPreference = 'Stop'
$desktop = Join-Path $PSScriptRoot '..\KYNOVELT\src\KYNOVELT.Desktop\bin\Release\net10.0-windows\KYNOVELT.Desktop.exe'
if (!(Test-Path -LiteralPath $desktop)) { throw 'Run dotnet build -c Release in KYNOVELT first.' }
Start-Process -FilePath $desktop -WindowStyle Normal
