param(
    [Parameter(Mandatory)][string]$Sdk,
    [Parameter(Mandatory)][string]$Scratch,
    [string]$PackageCache = (Join-Path $Scratch 'nuget'),
    [string[]]$Targets = @('win-x64', 'win-arm64', 'osx-x64', 'osx-arm64', 'linux-x64', 'linux-arm64')
)

$ErrorActionPreference = 'Stop'
$source = Split-Path -Parent $PSScriptRoot
$sourceFiles = Get-ChildItem -LiteralPath $source -File | Where-Object { $_.Extension -in '.cs','.csproj' }
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_HOME = Join-Path $Scratch 'dotnet-profile'
$env:NUGET_PACKAGES = $PackageCache
$staging = Join-Path $Scratch 'releases'
[IO.Directory]::CreateDirectory($staging) | Out-Null
$marketplace = Join-Path $source 'release/marketplace'

$Targets | ForEach-Object -ThrottleLimit 6 -Parallel {
    $ErrorActionPreference = 'Stop'
    $target = $_
    $staging = $using:staging
    $sdk = $using:Sdk
    $scratch = $using:Scratch
    $build = Join-Path $scratch "publish-$target"
    $stage = Join-Path $build 'marketplace'
    [IO.Directory]::CreateDirectory($build) | Out-Null
    foreach ($file in $using:sourceFiles) { Copy-Item -LiteralPath $file.FullName -Destination $build -Force }
    [IO.Directory]::CreateDirectory($stage) | Out-Null
    foreach ($item in Get-ChildItem -LiteralPath $using:marketplace -Force) {
        Copy-Item -LiteralPath $item.FullName -Destination $stage -Force -Recurse
    }
    $server = Join-Path $stage 'plugins/agent-mail-attachments/server'
    $log = Join-Path $build 'publish.log'
    & $sdk publish (Join-Path $build 'AgentMailAttachments.csproj') -c Release -r $target --self-contained true -o $server --nologo -p:DebugType=None -p:DebugSymbols=false *> $log
    if ($LASTEXITCODE -ne 0) {
        Write-Output "失败 $target"
        Get-Content -LiteralPath $log | Select-Object -Last 20
        throw "Publish failed for $target"
    }
    $exe = if ($target.StartsWith('win-')) { 'agent-mail-attachments.exe' } else { 'agent-mail-attachments' }
    if (!(Test-Path -LiteralPath (Join-Path $server $exe))) { throw "Missing app host for $target" }
    $source = $using:source
    $licenseDir = Join-Path $stage 'licenses'
    [IO.Directory]::CreateDirectory($licenseDir) | Out-Null
    Get-ChildItem -LiteralPath (Join-Path $source 'licenses') -File | Copy-Item -Destination $licenseDir -Force
    Copy-Item -LiteralPath (Join-Path $source 'THIRD-PARTY-NOTICES.md') -Destination $stage -Force
    $deps = Get-Content -Raw -LiteralPath (Join-Path $server 'agent-mail-attachments.deps.json') | ConvertFrom-Json -AsHashtable
    foreach ($library in $deps.libraries.Keys) {
        if (-not $library.StartsWith('runtimepack.')) { continue }
        $runtime, $version = $library.Substring(12).Split('/',2)
        $runtimeDir = Join-Path $env:NUGET_PACKAGES (Join-Path $runtime.ToLowerInvariant() $version)
        $terms = @(Get-ChildItem -LiteralPath $runtimeDir -File | Where-Object Name -Match '^(LICENSE|THIRD-PARTY-NOTICES)\.TXT$')
        if ($terms.Count -lt 2) { throw "Missing license files for $library" }
        foreach ($notice in $terms) {
            Copy-Item -LiteralPath $notice.FullName -Destination (Join-Path $licenseDir ($runtime + '-' + $notice.Name)) -Force
        }
    }
    $manifestPath = Join-Path $stage 'plugins/agent-mail-attachments/mcp.json'
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json -AsHashtable
    $manifest.mcpServers['agent-mail-attachments'].command = '${PLUGIN_ROOT}/server/' + $exe
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    $output = Join-Path $staging "agent-mail-attachments-$target.zip"
    $new = $output + '.new'
    if (Test-Path -LiteralPath $new) { Remove-Item -LiteralPath $new }
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $new, [IO.Compression.CompressionLevel]::Fastest, $false)
    Move-Item -LiteralPath $new -Destination $output -Force
    Write-Output "$target 完成 $((Get-Item -LiteralPath $output).Length) bytes"
}

foreach($target in $Targets) {
    if (!(Test-Path -LiteralPath (Join-Path $staging "agent-mail-attachments-$target.zip"))) {
        throw "Missing release archive for $target"
    }
}
