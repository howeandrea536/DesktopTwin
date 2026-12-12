[CmdletBinding(DefaultParameterSetName = 'Tool')]
param(
    [Parameter(ParameterSetName = 'List')]
    [switch]$List,

    [Parameter(ParameterSetName = 'Tool', Mandatory = $true)]
    [string]$Tool,

    [Parameter(ParameterSetName = 'Tool')]
    [string]$Arguments = '{}',

    [Parameter(ParameterSetName = 'Tool')]
    [string]$ArgumentsFile,

    [int]$Port = 39721,

    [Parameter(ParameterSetName = 'Tool')]
    [string]$SaveImages,

    [switch]$Raw
)

$ErrorActionPreference = 'Stop'
$secretPath = Join-Path $env:LOCALAPPDATA 'DesktopTwin\Secrets\mcp-token.json'
if (-not (Test-Path $secretPath)) {
    throw "MCP token file not found: $secretPath"
}

$token = (Get-Content $secretPath -Raw | ConvertFrom-Json).AccessToken
if ([string]::IsNullOrWhiteSpace($token)) {
    throw "MCP token is empty."
}

$uri = "http://127.0.0.1:$Port/mcp/$token"
$headers = @{ Authorization = "Bearer $token" }
$nextId = 1

function Rpc([string]$Method, $Params, [int]$TimeoutSec = 120) {
    $script:nextId++
    $body = @{ jsonrpc = '2.0'; id = $script:nextId; method = $Method }
    if ($null -ne $Params) { $body.params = $Params }
    $json = $body | ConvertTo-Json -Depth 30 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $response = Invoke-RestMethod -Method Post -Uri $uri -Headers $headers `
        -ContentType 'application/json; charset=utf-8' -Body $bytes -TimeoutSec $TimeoutSec
    if ($null -ne $response.error) {
        throw "JSON-RPC error $($response.error.code): $($response.error.message)"
    }
    return $response
}

Rpc 'initialize' @{
    protocolVersion = '2025-06-18'
    capabilities = @{}
    clientInfo = @{ name = 'desktopctl'; version = '1.0' }
} | Out-Null

if ($List) {
    $tools = Rpc 'tools/list' @{}
    foreach ($entry in $tools.result.tools) {
        $flags = @()
        if ($entry.annotations.readOnlyHint) { $flags += 'read-only' }
        if ($entry.annotations.destructiveHint) { $flags += 'destructive' }
        if ($entry.annotations.openWorldHint) { $flags += 'open-world' }
        $suffix = if ($flags.Count -gt 0) { ' [' + ($flags -join ',') + ']' } else { '' }
        Write-Host ("{0}{1}`n  {2}" -f $entry.name, $suffix, $entry.description)
    }
    exit 0
}

if ($ArgumentsFile) {
    if (-not (Test-Path $ArgumentsFile)) {
        throw "Arguments file not found: $ArgumentsFile"
    }
    $Arguments = Get-Content $ArgumentsFile -Raw
}

try {
    $argumentObject = $Arguments | ConvertFrom-Json
}
catch {
    throw "Arguments must be a JSON object: $($_.Exception.Message)"
}

$result = Rpc 'tools/call' @{ name = $Tool; arguments = $argumentObject }
$text = $null
$imageIndex = 0
foreach ($item in $result.result.content) {
    if ($item.type -eq 'text') {
        if ($null -eq $text) { $text = $item.text } else { $text += "`n" + $item.text }
    }
    elseif ($item.type -eq 'image') {
        $imageIndex++
        if (-not $SaveImages) {
            $SaveImages = Join-Path $env:TEMP 'desktopctl-images'
        }
        if (-not (Test-Path $SaveImages)) {
            New-Item -ItemType Directory -Path $SaveImages -Force | Out-Null
        }
        $extension = if ($item.mimeType -eq 'image/jpeg') { 'jpg' } else { 'png' }
        $path = Join-Path $SaveImages ("{0}-{1}.{2}" -f $Tool, $imageIndex, $extension)
        [IO.File]::WriteAllBytes($path, [Convert]::FromBase64String($item.data))
        Write-Host "image: $path"
    }
}

if ($null -ne $text) {
    if ($Raw) {
        Write-Output $text
    }
    elseif ($text.TrimStart().StartsWith('{') -or $text.TrimStart().StartsWith('[')) {
        try {
            $text | ConvertFrom-Json | ConvertTo-Json -Depth 30
        }
        catch {
            Write-Output $text
        }
    }
    else {
        Write-Output $text
    }
}

if ($result.result.isError) {
    exit 1
}
