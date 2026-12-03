<#
.SYNOPSIS
  Connects the Job Hunter bot to Djinni's official MCP server (the "AI-асистенти" tab on djinni.co).

.DESCRIPTION
  1. Runs `djinni-auth` locally: a browser opens on djinni.co, you approve access for "Job Hunter bot".
  2. Writes the client id and refresh token into the server's .env over SSH (a timestamped backup of .env is kept)
     and restarts the bot. The token never appears on a command line, in the console or in shell history.

  The bot then keeps the token fresh by itself (data/djinni-mcp.json on the server).
  To revoke: djinni.co → Мій акаунт → AI-асистенти → remove "Job Hunter bot".

.EXAMPLE
  ./scripts/connect-djinni-mcp.ps1 -SshHost my-server -ComposeDir /opt/jobhunter -Service jobhunter

.EXAMPLE
  # a shared compose file that maps ${DJINNI_MCP_CLIENT_ID} / ${DJINNI_MCP_REFRESH_TOKEN} into the container
  ./scripts/connect-djinni-mcp.ps1 -SshHost my-server -ComposeDir /opt/sites -Service systematia -ComposeVariables
#>
param(
    [Parameter(Mandatory)] [string] $SshHost,
    [string] $ComposeDir = "/opt/jobhunter",
    [string] $Service = "jobhunter",
    # .env holds DJINNI_MCP_CLIENT_ID / DJINNI_MCP_REFRESH_TOKEN instead of DjinniMcp__ClientId / DjinniMcp__RefreshToken
    [switch] $ComposeVariables
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)   # the CLI prints Ukrainian text
. (Join-Path $PSScriptRoot "ServerEnv.ps1")
$repo = Split-Path $PSScriptRoot -Parent
$cli = Join-Path $repo "src/SystematiaBot.Cli"

$script:clientId = $null
$script:refreshToken = $null
try {
    $ErrorActionPreference = "Continue"   # build warnings on stderr are not failures
    Write-Host "Зараз відкриється браузер: увійди в Djinni (особистий акаунт) і дозволь доступ для «Job Hunter bot».`n"
    & dotnet run --project $cli -- djinni-auth 2>&1 | ForEach-Object {
        $line = "$_"
        if ($line -match '^DjinniMcp__ClientId=(.+)$') { $script:clientId = $Matches[1].Trim(); Write-Host "DjinniMcp__ClientId=$($script:clientId)" }
        elseif ($line -match '^DjinniMcp__RefreshToken=(.+)$') { $script:refreshToken = $Matches[1].Trim(); Write-Host "DjinniMcp__RefreshToken=***" }
        else { Write-Host $line }
    }
}
finally {
    $ErrorActionPreference = "Stop"
}

if (-not $script:clientId -or -not $script:refreshToken) { throw "Доступ не отримано, дивись повідомлення вище." }

$names = if ($ComposeVariables) { "DJINNI_MCP_CLIENT_ID", "DJINNI_MCP_REFRESH_TOKEN" }
         else { "DjinniMcp__ClientId", "DjinniMcp__RefreshToken" }
Set-ServerEnv -SshHost $SshHost -ComposeDir $ComposeDir -Service $Service -Values ([ordered]@{
    $names[0] = $script:clientId
    $names[1] = $script:refreshToken
})

Write-Host "`n✅ Djinni MCP підключено. Через хвилину в боті: /status → «Djinni MCP: ✅»."
