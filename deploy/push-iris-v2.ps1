$ErrorActionPreference = "Stop"

$drive = if (Test-Path "G:\My Drive\1.Work") { "G:" } elseif (Test-Path "H:\My Drive\1.Work") { "H:" } else { throw "Cannot find G:\My Drive or H:\My Drive" }

$src = "$drive\My Drive\1.Work\ATGT\Tool ATGT\revit-mcp-platform"
$gitRepo = "C:\Users\Admin\.gemini\antigravity\brain\8f831af5-6ae7-4814-9fd7-37f0db2b9331\scratch\git-push-iris"
$devFolderName = "5. Ph" + [char]0x00F2 + "ng ph" + [char]0x00E1 + "t tri" + [char]0x1EC3 + "n"
$targetDev = Join-Path "$drive\My Drive\1.Work\0. IRIS sever\$devFolderName" "revit-mcp-platform"

Write-Host "1. Syncing to Git repo and pushing to GitHub..." -ForegroundColor Cyan
Set-Location $gitRepo
git pull --rebase origin main
robocopy $src $gitRepo /E /XD node_modules dist bin obj .git .github | Out-Null

git add .
git status --short
$changes = git status --porcelain
if ($changes) {
    git commit -m "Upgrade Iris MCP to v2.0 (17 tools: cRevit Roslyn C#, csharp_file, recipes, batch, PDF, undo, cancel, launch/stop)"
    git push origin main
} else {
    Write-Host "No new changes to commit." -ForegroundColor Yellow
}

Write-Host "`n2. Copying clean source to: $targetDev" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $targetDev -Force | Out-Null
robocopy $src $targetDev /MIR /XD node_modules dist bin obj .git | Out-Null

Write-Host "`nDONE!" -ForegroundColor Green
Write-Host " - GitHub Actions & Render.com are building/deploying Iris v2.0 (17 tools)." -ForegroundColor Green
Write-Host " - Clean source saved to: $targetDev" -ForegroundColor Green
