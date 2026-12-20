# Create a new, uncommitted checkout without changing the original nested Git repository.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dest = Join-Path $root ("artifacts\VendorSync-AI-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
if (Test-Path -LiteralPath $dest) { throw 'Snapshot already exists' }
git init --quiet --initial-branch=main $dest
if ($LASTEXITCODE) { throw 'Git initialization failed' }
$metadata = Join-Path $dest '.git'
$files = @(git -c core.quotePath=false --git-dir=$metadata --work-tree=$root ls-files --others --exclude-standard -- .gitignore README.md Prepare-Source.ps1 VENDORSYNC_AI)
if ($LASTEXITCODE) { throw 'File discovery failed' }
$desktop = Join-Path $root 'VendorSyncAI'
$files += @(git -c core.quotePath=false --git-dir=$metadata --work-tree=$desktop ls-files --others --exclude-standard -- .gitignore .gitattributes AGENTS.md VendorSyncAI.slnx src tests prototypes docs scripts | ForEach-Object { "VendorSyncAI/$_" })
if ($LASTEXITCODE) { throw 'Desktop discovery failed' }
foreach ($file in $files) {
    if ($file -match '(^|/)(\.git|\.env($|\.(?!example$))|AI_REF+ERENCES|SKYDIVE|GITHUB|VOICETEXT|\.venv[^/]*|bin|obj|node_modules|\.runtime|dist|artifacts|__pycache__)(/|$)|\.(key|dpapi|bin|onnx|pfx|pem)$') { throw "Excluded item $file" }
    $item = Get-Item -LiteralPath (Join-Path $root $file) -Force
    if ($item.Length -ge 100000000 -or $item.LinkType) { throw "Review size or link for $file" }
    $output = Join-Path $dest $file
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output))
    Copy-Item -LiteralPath $item.FullName -Destination $output
}
if (!(Test-Path "$dest/VendorSyncAI/src/VendorSyncAI.Desktop/VendorDeck.xaml") -or !(Test-Path "$dest/VENDORSYNC_AI/backend/main.py")) { throw 'Incomplete export' }
Write-Output "$($files.Count) local files in $dest"

