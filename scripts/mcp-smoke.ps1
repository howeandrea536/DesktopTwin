[CmdletBinding()]
param(
    [int]$Port = 39721,
    [switch]$KeepSession,
    [switch]$SkipUiFlow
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

$script:Uri = "http://127.0.0.1:$Port/mcp/$token"
$script:Headers = @{ Authorization = "Bearer $token" }
$script:NextId = 1
$notepadPid = $null
$startedSession = $false

function Rpc([string]$Method, $Params, [int]$TimeoutSec = 60) {
    $script:NextId++
    $body = @{ jsonrpc = '2.0'; id = $script:NextId; method = $Method }
    if ($null -ne $Params) { $body.params = $Params }
    $json = $body | ConvertTo-Json -Depth 20 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $response = Invoke-RestMethod -Method Post -Uri $script:Uri -Headers $script:Headers `
        -ContentType 'application/json; charset=utf-8' -Body $bytes -TimeoutSec $TimeoutSec
    if ($null -ne $response.error) {
        throw "JSON-RPC error $($response.error.code): $($response.error.message)"
    }
    return $response
}

function CallTool([string]$Name, $Arguments, [int]$TimeoutSec = 60) {
    return Rpc 'tools/call' @{ name = $Name; arguments = $Arguments } $TimeoutSec
}

function Payload($Result) {
    foreach ($item in $Result.result.content) {
        if ($item.type -eq 'text') {
            return $item.text | ConvertFrom-Json
        }
    }
    throw "Tool result has no text content."
}

function Assert-NotError($Result, [string]$Name) {
    if ($Result.result.isError) {
        $text = ($Result.result.content | Where-Object { $_.type -eq 'text' } | Select-Object -First 1).text
        throw "$Name failed: $text"
    }
}

try {
    Write-Host "MCP smoke test: http://127.0.0.1:$Port/mcp/<token>"

    $init = Rpc 'initialize' @{
        protocolVersion = '2025-06-18'
        capabilities = @{}
        clientInfo = @{ name = 'desktop-twin-smoke'; version = '1.0' }
    }
    Write-Host "server=$($init.result.serverInfo.name) protocol=$($init.result.protocolVersion)"

    $tools = Rpc 'tools/list' @{}
    $names = @($tools.result.tools | ForEach-Object { $_.name })
    foreach ($required in @('desktop_observe', 'desktop_act', 'desktop_wait_until', 'desktop_status', 'desktop_doctor')) {
        if ($names -notcontains $required) {
            throw "Missing tool: $required (got $($names.Count) tools)"
        }
    }
    Write-Host "tools=$($names.Count)"

    $status = CallTool 'desktop_status' @{}
    Assert-NotError $status 'desktop_status'
    $sessionExistedBefore = [bool](Payload $status).session.sessionExists
    if (-not (Payload $status).session.connected) {
        $reconnect = CallTool 'desktop_session_reconnect' @{} 120
        if ($reconnect.result.isError) {
            $start = CallTool 'desktop_session_start' @{} 180
            Assert-NotError $start 'desktop_session_start'
            # 只有本次真正新建的会话才在收尾时注销，避免关掉别人已在用的会话。
            $startedSession = -not $sessionExistedBefore
        }
        $status = CallTool 'desktop_status' @{}
        Assert-NotError $status 'desktop_status'
        if (-not (Payload $status).session.connected) {
            throw "Child session is not connected."
        }
    }
    Write-Host "session=$((Payload $status).session.sessionId)"

    $agentDeadline = (Get-Date).AddSeconds(30)
    while ($true) {
        $agentStatus = CallTool 'desktop_status' @{} 30
        Assert-NotError $agentStatus 'desktop_status'
        if ((Payload $agentStatus).agentAvailable) {
            break
        }
        if ((Get-Date) -ge $agentDeadline) {
            throw "Child session is connected but the agent did not become available within 30s."
        }
        Start-Sleep -Seconds 1
    }
    Write-Host "agent=ready"

    if (-not $SkipUiFlow) {
        $launch = CallTool 'desktop_process_launch' @{
            target = 'notepad.exe'
            waitForWindow = @{ className = 'Notepad' }
            waitTimeoutMs = 15000
        } 60
        Assert-NotError $launch 'desktop_process_launch'
        $launchPayload = Payload $launch
        $notepadPid = [int]$launchPayload.processId
        $windowId = [long]$launchPayload.window.windowId
        Write-Host "notepad process=$notepadPid window=$windowId"

        $observe = CallTool 'desktop_observe' @{
            windowId = $windowId
            includeScreenshot = $true
            includeUia = $true
            includeWindows = $true
            format = 'jpeg'
            quality = 80
            maxWidth = 800
        } 60
        Assert-NotError $observe 'desktop_observe'
        $observePayload = Payload $observe
        if ($null -eq $observePayload.screenshot) {
            throw "desktop_observe did not return a screenshot."
        }
        if ($observePayload.screenshot.mimeType -ne 'image/jpeg') {
            throw "Expected image/jpeg, got $($observePayload.screenshot.mimeType)"
        }

        $edit = $observePayload.uia.nodes |
            Where-Object { $_.controlType -eq 'Document' } |
            Select-Object -First 1
        if ($null -eq $edit) {
            throw "Notepad edit element not found in UIA tree."
        }
        Write-Host "edit element=$($edit.elementId) screenshot=$($observePayload.screenshot.width)x$($observePayload.screenshot.height)"

        $marker = 'smoke-中文-' + (Get-Date -Format 'HHmmss')
        $act = CallTool 'desktop_act' @{
            windowId = $windowId
            snapshotId = $observePayload.snapshotId
            settleMs = 100
            screenshotAfter = $true
            format = 'jpeg'
            quality = 80
            maxWidth = 800
            steps = @(
                @{ action = 'click'; elementId = $edit.elementId },
                @{ action = 'type'; text = $marker; mode = 'clipboard' }
            )
        } 120
        Assert-NotError $act 'desktop_act'
        $actPayload = Payload $act
        foreach ($step in $actPayload.steps) {
            if ($step.ok -eq $false) {
                throw "Step $($step.index) $($step.action) effect=$($step.effect)"
            }
        }

        $getText = CallTool 'desktop_uia_get' @{
            elementId = $edit.elementId
            includeText = $true
            maxLength = 2000
        } 30
        Assert-NotError $getText 'desktop_uia_get'
        if (-not (Payload $getText).text.Contains($marker)) {
            throw "Typed marker not found in element text."
        }
        Write-Host "ui-flow=PASS effects=$(@($actPayload.steps | ForEach-Object { $_.effect }) -join ',')"
    }

    $doctor = CallTool 'desktop_doctor' @{}
    Assert-NotError $doctor 'desktop_doctor'
    $doctorPayload = Payload $doctor
    if ($null -ne $doctorPayload.agentCompatible -and -not $doctorPayload.agentCompatible) {
        $agentVersion = if ($null -ne $doctorPayload.agent) { $doctorPayload.agent.apiVersion } else { 'unknown' }
        throw "Agent API version is not compatible: $agentVersion"
    }
    Write-Host "doctor version=$($doctorPayload.version) agentApi=$($doctorPayload.agentApiVersion) log=$($doctorPayload.logDirectory)"

    Write-Host "PASS"
}
finally {
    if ($null -ne $notepadPid) {
        try {
            CallTool 'desktop_process_kill' @{ processId = $notepadPid } 30 | Out-Null
        }
        catch {
            Write-Warning "Failed to kill notepad ($notepadPid): $($_.Exception.Message)"
        }
    }

    if (-not $KeepSession -and $startedSession) {
        try {
            CallTool 'desktop_session_logoff' @{} 120 | Out-Null
        }
        catch {
            Write-Warning "Failed to log off the child session: $($_.Exception.Message)"
        }
    }
}
