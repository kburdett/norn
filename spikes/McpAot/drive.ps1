# Drives the spike over stdio like an MCP client would and prints each response.
#   pwsh drive.ps1 <exe> serve-stdio
#   pwsh drive.ps1 <exe> relay <pipe>        (with "serve-pipe <pipe>" already running)
param([Parameter(Mandatory)][string]$Exe, [Parameter(ValueFromRemainingArguments)][string[]]$Arguments)

$psi = [System.Diagnostics.ProcessStartInfo]::new($Exe)
foreach ($a in $Arguments) { $psi.ArgumentList.Add($a) }
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.UseShellExecute = $false
$p = [System.Diagnostics.Process]::Start($psi)
$p.StandardInput.AutoFlush = $true
$script:id = 0

function Send([string]$method, $params, [switch]$Notify) {
    $msg = [ordered]@{ jsonrpc = '2.0'; method = $method }
    if (-not $Notify) { $msg.id = ++$script:id }
    if ($null -ne $params) { $msg.params = $params }
    $p.StandardInput.WriteLine(($msg | ConvertTo-Json -Depth 20 -Compress))
    if ($Notify) { return }
    while ($true) {
        $line = $p.StandardOutput.ReadLine()
        if ($null -eq $line) { throw "server closed the stream; stderr: $($p.StandardError.ReadToEnd())" }
        $reply = $line | ConvertFrom-Json
        if ($reply.id -eq $script:id) { break }
    }
    "== $method $(if ($params) { $params | ConvertTo-Json -Depth 20 -Compress })"
    $line
}

$sw = [System.Diagnostics.Stopwatch]::StartNew()
Send initialize @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'drive.ps1'; version = '0' } } |
    ForEach-Object { $_ -replace '"protocolVersion":"[^"]*"', '"protocolVersion":"…"' }
$initMs = $sw.ElapsedMilliseconds
Send notifications/initialized -Notify
Send tools/list
Send tools/call @{ name = 'search_tasks'; arguments = @{ query = 'a' } }
Send tools/call @{ name = 'search_tasks'; arguments = @{ query = 'a'; limit = 1 } }
Send tools/call @{ name = 'get_task'; arguments = @{ uid = 'a2' } }
Send tools/call @{ name = 'get_task'; arguments = @{ uid = 'nope' } }
Send tools/call @{ name = 'create_task'; arguments = @{ title = 'Plain' } }
Send tools/call @{ name = 'create_task'; arguments = @{ title = 'Full'; due = '2026-12-24'; priority = 'High'; list = 'Personal' } }
Send tools/call @{ name = 'create_task'; arguments = @{ title = 'Bad date'; due = 'tomorrow' } }
Send tools/call @{ name = 'create_task'; arguments = @{ title = 'Bad enum'; priority = 'Urgent' } }
Send tools/call @{ name = 'no_such_tool'; arguments = @{} }
Send resources/list
Send resources/templates/list
Send resources/read @{ uri = 'norn://today' }
Send resources/read @{ uri = 'norn://tasks/a3' }
Send prompts/list
Send prompts/get @{ name = 'plan_my_day'; arguments = @{ hours = '3' } }
"== total $($sw.ElapsedMilliseconds) ms (initialize $initMs ms)" | Write-Host
$p.StandardInput.Close()
if (-not $p.WaitForExit(5000)) { $p.Kill(); Write-Host 'server did not exit on stdin close' }
else { Write-Host "server exited $($p.ExitCode)" }
