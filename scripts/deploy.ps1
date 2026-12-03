<#
.SYNOPSIS
  Ships the committed HEAD to the server and rebuilds the bot container.
.DESCRIPTION
  git archive HEAD -> scp -> /opt/sites/<service> (the previous copy stays in <service>.prev),
  docker compose build + up -d. If the image does not build, the previous source is put back.
  Only committed code is shipped: local edits and untracked files (secrets, data) never leave the PC.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\deploy.ps1
#>
param(
    [string]$SshHost = 'shafa-server',
    [string]$ComposeDir = '/opt/sites',
    [string]$Service = 'systematia'
)

$ErrorActionPreference = 'Continue'
$OutputEncoding = New-Object System.Text.UTF8Encoding $false
$root = Split-Path $PSScriptRoot -Parent
$tar = Join-Path $env:TEMP 'jobhunter-src.tar'

$head = git -C $root log --oneline -1
Write-Host "Деплою $head → ${SshHost}:$ComposeDir/$Service"

git -C $root archive --format=tar -o $tar HEAD
if ($LASTEXITCODE -ne 0) { throw 'git archive не вдався' }

scp -q -o BatchMode=yes $tar "${SshHost}:/tmp/jobhunter-src.tar"
if ($LASTEXITCODE -ne 0) { throw 'scp не вдався' }

$remote = @"
set -e
cd '$ComposeDir'
rm -rf '$Service.new' && mkdir '$Service.new' && tar -xf /tmp/jobhunter-src.tar -C '$Service.new'
rm -rf '$Service.prev' && mv '$Service' '$Service.prev' && mv '$Service.new' '$Service'
if ! docker compose build '$Service' >/tmp/jobhunter-build.log 2>&1; then
  tail -40 /tmp/jobhunter-build.log
  rm -rf '$Service.failed' && mv '$Service' '$Service.failed' && mv '$Service.prev' '$Service'
  echo DEPLOY-FAILED
  exit 1
fi
docker compose up -d '$Service' 2>&1
rm -f /tmp/jobhunter-src.tar
echo DEPLOYED
"@

$out = $remote | ssh -o BatchMode=yes $SshHost "sed '1s/^\xEF\xBB\xBF//' | tr -d '\r' | bash -s" 2>&1
$out | ForEach-Object { "$_" }
Remove-Item $tar -ErrorAction SilentlyContinue
if (-not ($out -match 'DEPLOYED')) { throw 'Деплой не вдався (див. вивід вище)' }
Write-Host '✅ Задеплоєно.'
