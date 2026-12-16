$ErrorActionPreference = "Stop"
$src = "G:\My Drive\1.Work\ATGT\Tool ATGT\revit-mcp-platform"
$dst = "C:\Users\Admin\.gemini\antigravity\brain\8f831af5-6ae7-4814-9fd7-37f0db2b9331\scratch\git-push-iris"

Set-Location $dst
git pull --rebase origin main
robocopy $src $dst /E /XD node_modules dist bin obj .git .github | Out-Null

git add .
git status --short
git commit -m "Upgrade Iris MCP to v2.0 (cRevit Roslyn C# engine, recipes, batch, PDF export, undo, cancel)"
git push origin main
Write-Host "`nDONE! GitHub Actions & Render.com dang tu dong build va deploy Iris v2.0." -ForegroundColor Green
