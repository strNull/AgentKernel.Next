#requires -Version 7.2
[CmdletBinding()]
param([switch]$DownloadSdk)
# Run in a new pwsh process. Nothing is installed globally.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$PSNativeCommandUseErrorActionPreference = $false
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'This verification path requires Windows x64 and PowerShell 7.2+.'
}
$source = Split-Path -Parent $PSScriptRoot
$root = Join-Path ([IO.Path]::GetTempPath()) ('ak-' + [Guid]::NewGuid().ToString('N').Substring(0,12))
$repo = Join-Path $root 'AgentKernel.Next'
$log = Join-Path $root 'evidence'
$clock = [Diagnostics.Stopwatch]::StartNew()
$steps = [Collections.Generic.List[object]]::new()
$check = [ordered]@{ status='INCOMPLETE'; started=[DateTimeOffset]::Now.ToString('o'); steps=$steps }
$official = 'https://api.nuget.org/v3/index.json'
$issues = [Collections.Generic.List[string]]::new()
$coreTests = Get-Content "$PSScriptRoot/core-tests.txt"
$filter = (($coreTests | ForEach-Object { "FullyQualifiedName~$_" }) -join '|')
[void](New-Item -ItemType Directory -Path $root)
[void](New-Item -ItemType Directory -Path $repo,$log)
Write-Host "Private evidence directory: $log"
function Save-Summary {
    $check.elapsedSeconds = [math]::Round($clock.Elapsed.TotalSeconds,3)
    $check | ConvertTo-Json -Depth 12 | Set-Content "$log/summary.json" -Encoding utf8
}
function Invoke-Sdk([string]$Label, [string[]]$Arguments) {
    $file = Join-Path $log "$Label.log"
    $watch = [Diagnostics.Stopwatch]::StartNew()
    Write-Host "Running $Label"
    $info = [Diagnostics.ProcessStartInfo]::new($dotnet)
    $info.WorkingDirectory = (Get-Location).ProviderPath
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.Encoding]::UTF8
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $proc = [Diagnostics.Process]::Start($info)
    try {
        $outText = $proc.StandardOutput.ReadToEndAsync()
        $errText = $proc.StandardError.ReadToEndAsync()
        $timedOut = !$proc.WaitForExit(5400000)
        if ($timedOut) { $proc.Kill($true); $proc.WaitForExit() }
        if (!$outText.Wait(30000) -or !$errText.Wait(30000)) { throw "Unable to collect output from $Label" }
        [IO.File]::WriteAllText($file,$outText.Result)
        [IO.File]::WriteAllText("$file.stderr",$errText.Result)
        $rc = if ($timedOut) { -1 } else { $proc.ExitCode }
    } finally { $proc.Dispose() }
    $steps.Add([ordered]@{ name=$Label; args=$Arguments; exit=$rc; seconds=[math]::Round($watch.Elapsed.TotalSeconds,3) })
    Save-Summary
    if ($rc -ne 0 -and $Label -in 'test-Release','test-Debug' -and (Test-Path "$log/$Label.trx")) {
        # Never stream TRX parameters, exception text, file paths or test output into public logs.
        try {
            [xml]$trx = Get-Content -LiteralPath "$log/$Label.trx" -Raw
            $failed = $trx.SelectNodes("//*[local-name()='UnitTestResult' and @outcome='Failed']")
            Write-Host "Failed tests: $($failed.Count)"
            foreach ($row in $failed | Select-Object -First 10) {
                $method = $row.GetAttribute('testName').Split('(')[0]
                if ($method -cnotmatch '^AgentKernel\.Next\.Core\.Tests\.[A-Za-z0-9_]+\.[A-Za-z0-9_]+$') { continue }
                $message = $row.SelectSingleNode(".//*[local-name()='ErrorInfo']/*[local-name()='Message']")?.InnerText
                $stack = $row.SelectSingleNode(".//*[local-name()='ErrorInfo']/*[local-name()='StackTrace']")?.InnerText
                $kind = [regex]::Match([string]$message, '^[A-Za-z0-9_.]+Exception\b').Value
                $line = [regex]::Match([string]$stack, '\.cs:line (\d+)').Groups[1].Value
                Write-Host "Failed test: $method $kind line=$line"
            }
        } catch {
            Write-Host 'TRX failure summary unavailable.'
        }
    }
    if ($rc -ne 0) { throw "$Label failed with exit code $rc. See $file." }
    if (Select-String -LiteralPath $file,"$file.stderr" -Quiet -Pattern '\b(?:NU19\d\d|NU30\d\d|NU1603|NU1605|NU1701)\b' ) {
        $issues.Add("Review audit or dependency warning in $Label")
    }
}
function New-Cache([string]$Name) {
    $cache = Join-Path $root $Name
    foreach ($key in @('DOTNET_CLI_HOME','NUGET_PACKAGES','NUGET_HTTP_CACHE_PATH','NUGET_PLUGINS_CACHE_PATH','NUGET_SCRATCH','TEMP','APPDATA','LOCALAPPDATA','USERPROFILE')) {
        $path = Join-Path $cache $key
        [void](New-Item -ItemType Directory -Path $path)
        [Environment]::SetEnvironmentVariable($key,$path,'Process')
    }
    $env:TMP=$env:TEMP
    $env:HOME=$env:USERPROFILE
    if (@(Get-ChildItem -LiteralPath $env:NUGET_PACKAGES -Force).Count) { throw 'Package cache not empty.' }
}
function Confirm-Suite([string]$Tag, [int]$Minimum) {
    [xml]$xml = Get-Content "$log/$Tag.trx" -Raw
    $nodes = @($xml.TestRun.Results.UnitTestResult)
    $counts = $xml.TestRun.ResultSummary.Counters
    if ($xml.TestRun.ResultSummary.outcome -ne 'Completed' -or [int]$counts.executed -ne $nodes.Count -or
        $nodes.Count -lt $Minimum -or $nodes.Count -ne [int]$counts.total -or
        @($nodes.executionId | Sort-Object -Unique).Count -ne $nodes.Count -or
        [int]$counts.passed -ne $nodes.Count -or @($nodes | Where-Object outcome -ne 'Passed').Count) {
        throw "Incomplete suite $Tag"
    }
    foreach ($class in $coreTests) {
        if (!($nodes.testName -like "*.$class.*")) { throw "Missing $class in $Tag" }
    }
    $probe = @($nodes | Where-Object testName -like '*ReleaseEnvironmentTests.TestHostRunsOnTargetRuntime')
    if ($probe.Count -ne 1 -or $probe[0].Output.StdOut -notmatch 'Runtime=\.NET 10\.0\.\d+ Target=\.NETCoreApp,Version=v10\.0 Host=\S+ HostVersion=\d+') {
        throw 'Actual .NET 10 test host evidence is missing.'
    }
    $check[$Tag] = @{ passed=$nodes.Count; host=$probe[0].Output.StdOut.Trim() }
    Save-Summary
}
function Confirm-Lessons([string]$Text) {
    $parts = [regex]::Split($Text,'(?m)^[1-5] · ')
    $order = ([regex]::Matches($Text,'(?m)^[1-5](?= · )') | ForEach-Object Value) -join ''
    if ($order -ne '12345' -or [regex]::Matches($Text,'(?m)^\[离线\]').Count -ne 3 -or
        $Text.Contains('[真实模型]') -or $parts[1] -notmatch '已完成，3 个片段。最终回复 > \S' -or
        $parts[2] -notmatch '回填 > read_sales \[[^]]+\] 1255' -or
        $parts[3] -notmatch '(?s)read_sales\(east\) = 1255.*read_sales\(west\) = 2730.*回填 > add_cents \[[^]]+\] 3985' -or
        $parts[4] -notmatch '(?s)Rejected > 执行 0 次，目标文件不存在。.*Approved > 执行 1 次，读回一致。' -or
        $parts[5] -notmatch '(?s)待审批 > (?<id>\S+) .*已暂停。.*AwaitingApproval，审批 \k<id>\s+.*Approved > 执行 1 次，读回一致。') {
        throw 'Incomplete offline lessons, tool results or approval continuity.'
    }
}
function Confirm-Tutorial([string]$Tag) {
    $t = Get-Content "$log/$Tag.log" -Raw
    Confirm-Lessons $t
    $ids = @([regex]::Matches($t,'(?m)^PID (\d+) ') | ForEach-Object { $_.Groups[1].Value } | Sort-Object -Unique)
    if ($ids.Count -ne 3 -or [regex]::Matches($t,'Runtime=\.NET 10\.0\.\d+ Target=\.NETCoreApp,Version=v10\.0').Count -ne 3 -or
        [regex]::Matches($t,'Approved >').Count -ne 2) {
        throw "Expected three different .NET 10 processes and two approvals in $Tag"
    }
    $check[$Tag] = @{ processIds=$ids; offline=$true }
}
function Confirm-Graph {
    $projects = @(Get-ChildItem -Path ./src,./tests,./samples,./examples -Filter *.csproj -Recurse -File)
    if ($projects.Count -ne 16) { throw 'Unexpected number of projects.' }
    $rows = foreach ($p in $projects) {
        $a = Get-Content (Join-Path $p.Directory 'obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
        $sources = @($a.project.restore.sources.Keys)
        $folders = @($a.packageFolders.Keys)
        if ($sources.Count -ne 1 -or $sources[0] -ne $official -or $folders.Count -ne 1 -or
            $folders[0].TrimEnd('\','/') -ne $env:NUGET_PACKAGES -or
            $a.project.frameworks.Count -ne 1 -or !$a.project.frameworks.Contains('net10.0')) {
            throw "Unexpected target, fallback cache or source in $($p.BaseName)"
        }
        $dependencies = $a.project.frameworks['net10.0']['dependencies']
        foreach ($id in $a.libraries.Keys) {
            $lib = $a.libraries[$id]
            if ($lib.type -ne 'package') { continue }
            $package,$version = $id.Split('/')
            $folder = Join-Path $env:NUGET_PACKAGES $lib.path
            $meta = Get-Content (Join-Path $folder '.nupkg.metadata') -Raw | ConvertFrom-Json
            $file = Join-Path $folder "$package.$version.nupkg"
            if ($meta.source -ne $official -or $meta.contentHash -ne $lib.sha512) { throw "Incorrect provenance for $id" }
            [pscustomobject]@{ project=$p.BaseName; framework='net10.0'; id=$id; source=$meta.source
                direct=($null -ne $dependencies -and $dependencies.Contains($package))
                sha256=(Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash; file=$file }
        }
    }
    $rows | Select-Object * -ExcludeProperty file | ConvertTo-Json -Depth 5 -AsArray | Set-Content "$log/graph.json"
    $packages = @($rows.file | Sort-Object -Unique)
    if (!$packages.Count) { throw 'No restored packages.' }
    $check.projects=$projects.Count
    $check.packages=$packages.Count
    Invoke-Sdk 'verify-signatures' (@('nuget','verify','--all','--configfile','NuGet.Config') + $packages)
    foreach ($mode in 'vulnerable','deprecated') {
        Invoke-Sdk $mode @('package','list','--project','AgentKernel.Next.sln','--no-restore','--include-transitive',"--$mode",'--format','json','--output-version','1')
        Confirm-PackageReport $mode $projects
    }
}
function Confirm-PackageReport([string]$Mode, [array]$Projects) {
    $report = Get-Content "$log/$Mode.log" -Raw | ConvertFrom-Json -AsHashtable
    $options = $report['parameters'] -split '\s+'
    if ($report['version'] -ne 1 -or !$report['projects'] -or
        "--$Mode" -notin $options -or '--include-transitive' -notin $options) {
        throw "Incomplete $Mode report"
    }
    if ($report['problems']) { $issues.Add("Inspect query problems in $Mode.log") }
    if (@($report['sources']).Count -ne 1 -or $report['sources'][0] -ne $official) {
        throw "Unexpected sources in $Mode report"
    }
    $expected = @($Projects | ForEach-Object { $_.Name } | Sort-Object)
    $actual = @($report['projects'] | ForEach-Object { [IO.Path]::GetFileName($_['path']) } | Sort-Object)
    if (Compare-Object $expected $actual) { throw "Missing or unexpected projects in $Mode report" }
    $flagged = [Collections.Generic.List[string]]::new()
    foreach ($project in $report['projects']) {
        foreach ($framework in $project['frameworks']) {
            foreach ($bucket in 'topLevelPackages','transitivePackages') {
                foreach ($package in $framework[$bucket]) {
                    if ($Mode -eq 'vulnerable' -and $package['vulnerabilities']) {
                        $issues.Add("Review vulnerability report for $($package['id'])")
                    }
                    if ($Mode -eq 'deprecated') { $flagged.Add($package['id']) }
                }
            }
        }
    }
    if ($Mode -eq 'deprecated') { $check.deprecated = @($flagged | Sort-Object -Unique) }
}
Push-Location $root
try {
    Save-Summary
    if ($DownloadSdk) {
        $url = 'https://builds.dotnet.microsoft.com/dotnet/Sdk/10.0.405/dotnet-sdk-10.0.405-win-x64.zip'
        $sha = '0f6f74b00a3a610520f722ae54ef00fdd5039df797eae23f42ed705a0d7d156759ca4aedbf888f5039d60d75e9a547e330e03e3f73a567a06c519fb09237c282'
        $archive = Join-Path $root 'sdk.zip'
        $check.sdkSource=$url
        Save-Summary
        Invoke-WebRequest -Uri $url -OutFile $archive -MaximumRedirection 0 -TimeoutSec 900
        if ((Get-FileHash -LiteralPath $archive -Algorithm SHA512).Hash -ne $sha) { throw 'Microsoft SDK checksum mismatch.' }
        $check.downloadSeconds = [math]::Round($clock.Elapsed.TotalSeconds,3)
        [IO.Compression.ZipFile]::ExtractToDirectory($archive,(Join-Path $root 'sdk'))
        $dotnet = Join-Path $root 'sdk/dotnet.exe'
    } else {
        $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    }
    $env:DOTNET_ROOT = Split-Path $dotnet
    $env:DOTNET_ROOT_X64 = $env:DOTNET_ROOT
    $env:PATH = "$env:DOTNET_ROOT;$env:PATH"
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
    $env:DOTNET_CLI_UI_LANGUAGE = 'en-US'
    $env:DOTNET_CLI_FORCE_UTF8_ENCODING = '1'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:NUGET_CERT_REVOCATION_MODE = 'online'
    $env:GIT_CONFIG_GLOBAL = 'NUL'
    $env:GIT_CONFIG_NOSYSTEM = '1'
    $env:GIT_TERMINAL_PROMPT = '0'
    foreach ($pattern in 'AGENTKERNEL_*','NUGET_CREDENTIALPROVIDERS_PATH','NUGET_PLUGIN_PATHS','NuGetPackageSourceCredentials_*','MSBuildSDKsPath','DOTNET_ROLL_FORWARD','NUGET_FALLBACK_PACKAGES') {
        foreach ($v in (Get-ChildItem -Path "Env:$pattern" -ErrorAction SilentlyContinue)) {
            [Environment]::SetEnvironmentVariable($v.Name,$null,'Process')
        }
    }

    # Copy build inputs only. No previous obj, binaries, repository configuration or user stores.
    foreach ($name in 'Directory.Build.props','global.json','NuGet.Config','AgentKernel.Next.sln') {
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination $repo
    }
    foreach ($dir in 'src','tests','examples','samples') {
        foreach ($f in Get-ChildItem -LiteralPath (Join-Path $source $dir) -File -Recurse) {
            $rel = [IO.Path]::GetRelativePath($source,$f.FullName)
            if ($rel -match '(^|[\\/])(obj|bin|TestResults|\.quickstart)[\\/]' -or
                ($f.Extension -notin '.cs','.csproj' -and $rel -notmatch '[\\/]Fixtures[\\/][^\\/]+\.txt$')) { continue }
            $dest = Join-Path $repo $rel
            [void][IO.Directory]::CreateDirectory((Split-Path -Parent $dest))
            [IO.File]::Copy($f.FullName,$dest)
        }
    }
    Copy-Item -LiteralPath "$repo/global.json","$repo/NuGet.Config" -Destination $root
    Set-Location $repo
    New-Cache 'walkthrough'
    Invoke-Sdk 'installed' @('--list-sdks')
    Invoke-Sdk 'version' @('--version')
    $selectedSdk = (Get-Content "$log/version.log" -Raw).Trim()
    if ($selectedSdk -notmatch '^10\.0\.\d+$') { throw 'A stable .NET 10 SDK is required.' }
    $check.sdk = $selectedSdk
    Invoke-Sdk 'runtimes' @('--list-runtimes')
    $demo='examples/AgentKernel.QuickStart'
    $quick = [Diagnostics.Stopwatch]::StartNew()
    $restoreFlags = @('-m:1','--configfile','NuGet.Config','--no-http-cache','-p:NuGetAudit=true','-p:NuGetAuditMode=all','-p:NuGetAuditLevel=low')
    Invoke-Sdk 'first-restore' (@('restore',$demo) + $restoreFlags)
    Invoke-Sdk 'first-run' @('run','--project',$demo,'-c','Release','--no-restore','-p:BuildInParallel=false')
    $check.quickStartSeconds = [math]::Round($quick.Elapsed.TotalSeconds,3)
    Confirm-Tutorial 'first-run'

    # Use an independent source tree and a second empty cache for the full solution.
    $walkthrough = $repo
    $repo = Join-Path $root 'full/AgentKernel.Next'
    [void](New-Item -ItemType Directory -Path $repo)
    foreach ($f in Get-ChildItem -LiteralPath $walkthrough -Recurse -File) {
        $rel = [IO.Path]::GetRelativePath($walkthrough,$f.FullName)
        if ($rel -match '(^|[\\/])(obj|bin|TestResults|NuGet|\.quickstart)[\\/]') { continue }
        $dest = Join-Path $repo $rel
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent $dest))
        [IO.File]::Copy($f.FullName,$dest)
    }
    Set-Location $repo
    New-Cache 'full-cache'
    Invoke-Sdk 'restore' (@('restore','AgentKernel.Next.sln') + $restoreFlags)
    Confirm-Graph
    foreach ($cfg in 'Release','Debug') {
        Invoke-Sdk "build-$cfg" @('build','AgentKernel.Next.sln','-c',$cfg,'--no-restore','-m:1')
        $tag = "test-$cfg"
        $argsList = @('test','tests/AgentKernel.Next.Core.Tests','-c',$cfg,'--no-build','--no-restore','--logger',"trx;LogFileName=$tag.trx",'--results-directory',$log,'-m:1')
        if ($cfg -eq 'Debug') { $argsList += @('--filter',$filter) }
        Invoke-Sdk $tag $argsList
        if ($cfg -eq 'Release') { Confirm-Suite $tag 2863 } else { Confirm-Suite $tag 384 }
    }
    Invoke-Sdk 'tutorial' @('run','--project',$demo,'-c','Release','--no-build')
    Confirm-Tutorial 'tutorial'
    $app = Join-Path $root 'full/Consumer'
    [void](New-Item -ItemType Directory -Path $app)
    Copy-Item -LiteralPath "$PSScriptRoot/consumer/Consumer.csproj.in" -Destination "$app/Consumer.csproj"
    Copy-Item -LiteralPath "$PSScriptRoot/consumer/Program.cs" -Destination $app
    Set-Location $app
    Invoke-Sdk 'consumer-restore' @('restore','Consumer.csproj','--configfile',"$repo/NuGet.Config",'-m:1')
    Invoke-Sdk 'consumer-run' @('run','--project','Consumer.csproj','-c','Release','--no-restore','-p:BuildInParallel=false')
    if (!(Select-String -Path "$log/consumer-run.log" -Quiet -Pattern 'Pong .*Runtime=\.NET 10\.0\.')) { throw 'Consumer did not run on .NET 10.' }
    if ($issues.Count) { throw ($issues -join ', ') }
    $check.status = 'TECHNICAL_CHECKS_PASSED'
    Write-Host 'Checks completed. Review package licenses, deprecations and safety before approving any distribution.'
} catch {
    $check.failure = $_.Exception.Message
    throw
} finally {
    Save-Summary
    # Emit aggregate fields only. Keep local paths and raw TRX on the runner.
    $safe = [ordered]@{ status=$check.status; sdk=$check['sdk']; seconds=$check.elapsedSeconds
        projects=$check['projects']; packages=$check['packages']; deprecated=@($check['deprecated'] | Where-Object { $_ })
        warnings=$issues.Count; steps=@(foreach ($step in $steps) {
            [ordered]@{ name=$step.name; exit=$step.exit; seconds=$step.seconds }
        }) }
    foreach ($tag in 'test-Release','test-Debug') {
        if ($check.Contains($tag)) { $safe[$tag] = $check[$tag].passed }
    }
    $safe.quickStartSeconds = $check['quickStartSeconds']
    Write-Host ($safe | ConvertTo-Json -Compress -Depth 5)
    if ($env:GITHUB_STEP_SUMMARY) {
        @('### Windows x64 / .NET 10', '```json', ($safe | ConvertTo-Json -Depth 5), '```') |
            Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
    }
    Pop-Location
}
