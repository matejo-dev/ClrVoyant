# End-to-end smoke for the pod recipe, without a cluster: Docker containers that share what the
# containers of the pod in deploy/clrvoyant-sidecar.yaml share (PID namespace, network, /tmp).
# Builds SampleApp into an app image, that image into a sidecar (deploy/sidecar.Dockerfile), then
# attaches over HTTP, hits a breakpoint and lists the Tasks. Needs Docker and the .NET SDK.
# -ClrVoyantImage: an image already built from deploy/Dockerfile.
# -Runtimes: the .NET versions of the app to try.
param(
    [Parameter(Mandatory)][string]$ClrVoyantImage,
    [string[]]$Runtimes = @('8.0', '10.0'),
    [int]$Port = 3018
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$token = [guid]::NewGuid().ToString('N')
$run = "clrvoyant-smoke-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$work = Join-Path ([IO.Path]::GetTempPath()) $run

function Invoke-Docker {
    $out = & docker @args 2>&1
    if ($LASTEXITCODE -ne 0) { throw "docker $($args -join ' ') failed: $($out -join "`n")" }
    return $out
}

function Call($name, $arguments) {
    $body = @{ jsonrpc = '2.0'; id = 1; method = 'tools/call'; params = @{ name = $name; arguments = $arguments } } | ConvertTo-Json -Depth 8 -Compress
    $resp = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/" -Method Post -Body $body -ContentType 'application/json' -TimeoutSec 60 `
        -Headers @{ Authorization = "Bearer $token"; Accept = 'application/json, text/event-stream' }
    $text = if ($resp.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($resp.Content) } else { $resp.Content }
    $data = $text -split "`n" | Where-Object { $_ -like 'data:*' } | Select-Object -Last 1
    $msg = $(if ($data) { $data.Substring(5) } else { $text }) | ConvertFrom-Json
    if ($msg.error) { throw "$name`: $($msg.error | ConvertTo-Json -Compress)" }
    $answer = $msg.result.content[0].text
    if ($msg.result.isError) { throw "$name failed: $answer" }
    try { return $answer | ConvertFrom-Json } catch { return $answer }
}

$retried = $false
for ($i = 0; $i -lt $Runtimes.Count; $i++) {
    $version = $Runtimes[$i]
    $id = "$run-$($version.Replace('.', '-'))"
    $ctx = Join-Path $work $version
    try {
        Write-Host "`n[.NET $version] building the app image and its sidecar"
        dotnet build (Join-Path $root 'samples/SampleApp/SampleApp.csproj') -c Debug -f "net$version" -o (Join-Path $ctx 'app') -v q -nologo | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'building SampleApp failed' }
        # /app and a non-root user, as most app images have.
        Set-Content (Join-Path $ctx 'Dockerfile') @"
FROM mcr.microsoft.com/dotnet/aspnet:$version
WORKDIR /app
COPY app .
USER 1654
ENTRYPOINT ["dotnet", "SampleApp.dll"]
"@
        Invoke-Docker build -q -t "$id-app" $ctx | Out-Null
        Invoke-Docker build -q -f (Join-Path $root 'deploy/sidecar.Dockerfile') --build-arg "CLRVOYANT_IMAGE=$ClrVoyantImage" `
            --build-arg "APP_IMAGE=$id-app" -t "$id-sidecar" (Join-Path $root 'deploy') | Out-Null

        # "pause" stands for the pod: it holds the PID namespace and the network. Like an emptyDir,
        # the shared /tmp must be writable by any user.
        Invoke-Docker run -d --name "$id-pause" --user 0 --entrypoint sh -v "$id-tmp:/tmp" -p "127.0.0.1:${Port}:3001" "$id-app" -c 'chmod 1777 /tmp; exec sleep 600' | Out-Null
        Start-Sleep 1
        Invoke-Docker run -d --name "$id-app" --pid "container:$id-pause" -v "$id-tmp:/tmp" "$id-app" | Out-Null
        Invoke-Docker run -d --name "$id-sidecar" --pid "container:$id-pause" --network "container:$id-pause" -v "$id-tmp:/tmp" `
            --cap-add SYS_PTRACE --security-opt no-new-privileges -e "CLRVOYANT_AUTH_TOKEN=$token" "$id-sidecar" | Out-Null

        $app = $null
        foreach ($attempt in 1..30) {
            Start-Sleep 1
            try { $app = @(Call 'list_processes' @{}) | Where-Object { $_.commandLine -like '*SampleApp.dll*' } | Select-Object -First 1 } catch { $lastError = $_ }
            if ($app) { break }
        }
        if (-not $app) { throw "the app process was not seen from the sidecar. Last error: $lastError" }

        try { $session = Call 'debug_attach' @{ pid = $app.pid } }
        catch {
            # netcoredbg's fixed 5 s limit, which a first attach can exceed on a slow disk. It leaves
            # the app frozen, so the only valid second try is with a new app. Once.
            if ($retried -or "$_" -notlike '*0x80004005*') { throw }
            Write-Host "[retry] $_ Starting again with new containers."
            $retried = $true
            $i--
            continue
        }
        Write-Host "[ok] attached to pid $($app.pid), $($session.state)" -ForegroundColor Green
        Call 'set_function_breakpoint' @{ functionName = 'Calc.Compute' } | Out-Null
        $stop = Call 'wait_for_any_stop' @{ timeoutMs = 20000 }
        if ($stop.stop.reason -ne 'breakpoint') { throw "expected a breakpoint stop, got: $($stop | ConvertTo-Json -Compress -Depth 5)" }
        Write-Host "[ok] breakpoint hit at line $($stop.stop.line)" -ForegroundColor Green
        $tasks = Call 'list_tasks' @{ status = 'WaitingForActivation' }
        if ($tasks.total -lt 1) { throw 'list_tasks found no pending Task' }
        Write-Host "[ok] list_tasks: $($tasks.total) pending Tasks" -ForegroundColor Green
        Call 'debug_stop' @{} | Out-Null
        if ((Invoke-Docker inspect -f '{{.State.Running}}' "$id-app") -ne 'true') { throw 'the app did not survive the detach' }
        Write-Host '[ok] detached, the app keeps running' -ForegroundColor Green
    }
    catch {
        Write-Host (& docker logs "$id-sidecar" 2>&1 | Select-Object -Last 30 | Out-String)
        throw
    }
    finally {
        docker rm -f "$id-sidecar" "$id-app" "$id-pause" 2>&1 | Out-Null
        docker volume rm "$id-tmp" 2>&1 | Out-Null
        docker rmi -f "$id-sidecar" "$id-app" 2>&1 | Out-Null
        if (Test-Path $ctx) { Remove-Item -Recurse -Force $ctx }
    }
}
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
Write-Host "`nSIDECAR SMOKE PASSED" -ForegroundColor Green
