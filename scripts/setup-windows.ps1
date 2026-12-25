# Prepares a Windows PC to work on Boekhouding with Google Antigravity. Safe to run again.
#
# Installs only what is missing (Git, .NET SDK 10, Node.js, Docker Desktop, Antigravity), gets the code on the
# develop branch, fills a local demo database with made-up data and copies the handover prompt to the clipboard.
# It never touches the server, never overwrites your changes and stores no passwords.
# Works in Windows PowerShell 5.1: keep this file plain ASCII.
param(
    [string]$Folder = (Join-Path ([Environment]::GetFolderPath('Desktop')) 'boekhouding'),
    [switch]$SkipInstall,
    [switch]$SkipDatabase
)

$Repository = 'https://github.com/Shiva721254/boekhouding.git'
$Prompt = @'
You are taking over development of Boekhouding, a Dutch bookkeeping application (.NET 10, PostgreSQL 16, Vue 3). I am the owner. The previous agent has finished its work; everything you need is in this repository, https://github.com/Shiva721254/boekhouding. Do not assume access to any earlier chat.

Start with orientation only. Do not change files, commit, push, or merge in this first step.

1. Run `git fetch --prune`, `git status` and `git switch develop`, then `git pull --ff-only`. If I have uncommitted changes, stop and tell me.
2. Read `AGENTS.md` (your rules) and `HANDOVER.md` (status and next steps) completely.
3. Compare `HANDOVER.md` with reality: the last commits on `main` and `develop`, the open pull requests, and the highest migration number in `src/Boekhouding.Api/Migrations`. Report any difference. The code and GitHub win over the documents.
4. Check my computer: the versions of .NET SDK (10), Node.js (22 or newer) and Docker. `scripts/setup-windows.ps1` normally installed them and filled the local demo database. Tell me if something is missing. Do not install anything yourself.

Then report to me, in simple professional English:
- the current state in at most five sentences;
- what you may do on your own and what always needs my approval;
- the open work in two lists: what you can build now, and what waits for me or my bookkeeper;
- one recommended next task, with a short plan (files, tests, risks). Wait for my "go" before you build it.

Rules that apply from now on, also when a later message is short:
- `AGENTS.md` is binding. Work on `feature/<name>` branches from `develop` and open pull requests into `develop`.
- Never merge, release to `main`, deploy, or run commands on the server. Prepare the steps and I will run them. The server also hosts my live websites.
- Use synthetic data only. This repository is public: never commit passwords, tokens, the server address, personal e-mail addresses or real invoices.
- For anything financial, derive the expected result by hand in `tests/fixtures` before writing code. Do not invent Dutch tax rules; if a rule is unconfirmed, ask me.
- Do not weaken security controls, accounting rules or tests to make something pass.
- Work economically: read only the files the task needs, and run targeted tests first.
- Report only checks you really ran, with their results.
- I am a second-year IT student. Explain the concept first, then give an example. For manual steps, tell me exactly where to click and what to paste.
- Chat, code and documentation are in English. All text in the application is in Dutch, formal "u".
'@

function Write-Step([string]$Text) { Write-Host "`n== $Text" -ForegroundColor Cyan }

function Test-Command([string]$Name) { [bool](Get-Command $Name -ErrorAction SilentlyContinue) }

# Runs a program and stops with a clear message when it fails. A program that is not found throws by itself.
function Invoke-Checked([string]$Problem, [scriptblock]$Command) {
    $global:LASTEXITCODE = 0
    & $Command | Out-Host
    if ($LASTEXITCODE -ne 0) { throw $Problem }
}

# A program installed a moment ago is found only after PATH is read again. Entries of this window are kept.
function Update-Path {
    $registry = @([Environment]::GetEnvironmentVariable('Path', 'Machine'), [Environment]::GetEnvironmentVariable('Path', 'User'))
    $env:Path = (@($env:Path) + $registry | Where-Object { $_ }) -join ';'
}

function Install-IfMissing([string]$Name, [string]$Id, [bool]$Present) {
    if ($Present) { Write-Host "$Name is already installed."; return }
    if ($SkipInstall) { throw "$Name is missing." }
    if (-not (Test-Command 'winget')) { throw "winget is missing. Install 'App Installer' from the Microsoft Store and run this again." }
    Write-Host "Installing $Name. Click Yes if Windows asks for permission."
    Invoke-Checked "$Name could not be installed." {
        winget install --exact --id $Id --source winget --accept-package-agreements --accept-source-agreements
    }
    Update-Path
}

function Test-DotnetSdk { (Test-Command 'dotnet') -and [bool](dotnet --list-sdks | Where-Object { $_ -like '10.*' }) }

function Test-Node { (Test-Command 'node') -and [int]((node --version).TrimStart('v').Split('.')[0]) -ge 22 }

function Test-Antigravity {
    $places = @("$env:LOCALAPPDATA\Programs", $env:ProgramFiles) | Where-Object { $_ -and (Test-Path $_) }
    [bool]($places | ForEach-Object { Get-ChildItem $_ -Directory -Filter '*Antigravity*' })
}

function Install-Tools {
    Install-IfMissing 'Git' 'Git.Git' (Test-Command 'git')
    Install-IfMissing '.NET SDK 10' 'Microsoft.DotNet.SDK.10' (Test-DotnetSdk)
    Install-IfMissing 'Node.js' 'OpenJS.NodeJS.LTS' (Test-Node)
    if (-not $SkipDatabase) { Install-IfMissing 'Docker Desktop' 'Docker.DockerDesktop' (Test-Command 'docker') }
    if (-not $SkipInstall) { Install-IfMissing 'Antigravity' 'Google.Antigravity' (Test-Antigravity) }
}

function Get-Code {
    if (-not (Test-Path $Folder)) {
        Invoke-Checked 'The code could not be downloaded.' { git clone --branch develop $Repository $Folder }
        return
    }
    if (-not (Test-Path (Join-Path $Folder '.git'))) { throw "$Folder exists but is not the project. Rename that folder and run this again." }
    if (git -C $Folder status --porcelain --untracked-files=no) {
        throw "There is unsaved work in $Folder. Nothing was changed. Ask the agent to commit it first, then run this again."
    }
    Invoke-Checked 'The newest code could not be fetched.' { git -C $Folder fetch --prune origin }
    Invoke-Checked 'Could not switch to develop.' { git -C $Folder switch develop }
    Invoke-Checked 'Your develop branch has commits that are not on GitHub. Nothing was overwritten.' { git -C $Folder merge --ff-only origin/develop }
}

function Test-DockerReady {
    # cmd hides the error text: Windows PowerShell would turn it into an exception.
    cmd /c 'docker info >nul 2>&1'
    $LASTEXITCODE -eq 0
}

function Start-Docker {
    if (Test-DockerReady) { return }
    $app = Join-Path $env:ProgramFiles 'Docker\Docker\Docker Desktop.exe'
    if (Test-Path $app) { Start-Process $app }
    Write-Host 'Waiting for Docker Desktop (up to 4 minutes). Accept its terms if it asks.'
    for ($i = 0; $i -lt 48; $i++) {
        if (Test-DockerReady) { return }
        Start-Sleep -Seconds 5
    }
    throw 'Docker Desktop is not running yet. Open it, finish its first start (restart Windows if it asks), then run this again.'
}

function Initialize-App {
    Invoke-Checked 'The packages for the website could not be installed.' { npm.cmd ci --no-fund --no-audit }
    Invoke-Checked 'The website could not be built.' { npm.cmd run build:web }
    Invoke-Checked 'The application could not be built.' { dotnet build src/Boekhouding.Api -v quiet }
}

# On its first start PostgreSQL restarts once after creating the databases; only then does it answer on TCP.
function Wait-Database {
    for ($i = 0; $i -lt 30; $i++) {
        docker compose exec -T postgres pg_isready -q -h 127.0.0.1 -U postgres
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Seconds 2
    }
    throw 'The local database does not answer. Run: docker compose logs postgres'
}

function Initialize-Database {
    Start-Docker
    Invoke-Checked 'The local database did not start. Is another PostgreSQL using port 5432?' { docker compose up -d --wait }
    Wait-Database
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:ConnectionStrings__Default = 'Host=127.0.0.1;Port=5432;Username=postgres;Password=postgres;Database=boekhouding'
    Invoke-Checked 'The demo data could not be created. See "Troubleshooting" in README.md.' {
        dotnet run --no-build --project src/Boekhouding.Api -- --seed
    }
}

function Start-Setup {
    Write-Step '1/4 Programs'; Install-Tools
    Write-Step '2/4 Code'; Get-Code
    Push-Location $Folder
    try {
        Write-Step '3/4 Build'; Initialize-App
        Write-Step '4/4 Local demo database'
        if ($SkipDatabase) { Write-Host 'Skipped.' } else { Initialize-Database }
    } finally { Pop-Location }
    Set-Clipboard -Value $Prompt
    Write-Host "`nREADY. The handover prompt is on your clipboard." -ForegroundColor Green
    Write-Host "1. Open Antigravity and sign in with Google."
    Write-Host "2. New Project > Add Folder > $Folder > Create."
    Write-Host '3. Click in the message box, press Ctrl+V, then Enter.'
}

try { Start-Setup }
catch {
    Write-Host "`nSTOPPED: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host 'You can safely run the same line again after fixing this.'
    if ($env:CI) { throw }
}
