#requires -Version 5.1
[CmdletBinding()]
param(
    [switch] $WindowTests,
    [switch] $Portable,
    [switch] $PreviewPackage,
    [string] $PackageSource
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Push-Location -LiteralPath $PSScriptRoot
try {
    $sourceArgs = @('-m:1', '-p:UseSharedCompilation=false')
    if ($PackageSource) {
        $sourceArgs += "-p:RestoreSources=$((Resolve-Path -LiteralPath $PackageSource).Path)"
    }
    function Invoke-DotnetStep {
        & dotnet @args
        if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed (exit $LASTEXITCODE)" }
    }
    Invoke-DotnetStep build GameStretching.slnx -c Release @sourceArgs
    $checks = @()
    if ($WindowTests) { $checks += '--windows' }
    & './tests/Checks/bin/Release/net10.0-windows/Checks.exe' @checks
    if ($LASTEXITCODE -ne 0) { throw 'Checks failed' }
    & './tests/ScaleProbe/bin/Release/net10.0-windows/ScaleProbe.exe' --check
    if ($LASTEXITCODE -ne 0) { throw 'Scale geometry checks failed' }
    if ($PreviewPackage) {
        $previewStage = Join-Path $PSScriptRoot ('artifacts/preview-' + [guid]::NewGuid().ToString('N'))
        Invoke-DotnetStep publish src/GameStretching -c Release -r win-x64 --self-contained true -o $previewStage @sourceArgs
        Invoke-DotnetStep publish tests/StretchFixture -c Release -r win-x64 --self-contained true -o $previewStage @sourceArgs
        $previewZip = Join-Path $PSScriptRoot 'artifacts/GameStretching-Preview-win-x64.zip'
        Compress-Archive -Path (Join-Path $previewStage '*') -DestinationPath $previewZip -Force -CompressionLevel Optimal
        Write-Output $previewZip
    }
    if ($Portable) {
        $destination = Join-Path $PSScriptRoot 'artifacts/win-x64'
        $stage = Join-Path $PSScriptRoot ('artifacts/stage-' + [guid]::NewGuid().ToString('N'))
        foreach ($project in @('src/GameStretching', 'tests/StretchFixture', 'tests/ScaleProbe')) {
            Invoke-DotnetStep publish $project -c Release -r win-x64 --self-contained true -o $stage @sourceArgs
        }
        Copy-Item -LiteralPath 'README.md' -Destination $stage
        foreach ($directory in @('docs','probes')) {
            Get-ChildItem -LiteralPath $directory -File -Recurse -Include '*.md','*.cmd' | ForEach-Object {
                $relative = $_.FullName.Substring($PSScriptRoot.Length + 1)
                $target = Join-Path $stage $relative
                New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
                Copy-Item -LiteralPath $_.FullName -Destination $target
            }
        }
        $root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'artifacts'))
        foreach ($folder in @($destination, $stage)) {
            if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($folder)) -ne $root) { throw 'Invalid output path' }
            if ((Test-Path -LiteralPath $folder) -and ((Get-Item -LiteralPath $folder).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Refusing to move a reparse point'
            }
        }
        if (Test-Path -LiteralPath $destination) {
            $backup = Join-Path $PSScriptRoot ('artifacts/previous-' + [guid]::NewGuid().ToString('N'))
            Move-Item -LiteralPath $destination -Destination $backup
        }
        Move-Item -LiteralPath $stage -Destination $destination
        $version = ([xml](Get-Content -Raw -LiteralPath 'Directory.Build.props')).Project.PropertyGroup.Version
        $zip = Join-Path $PSScriptRoot "artifacts/GameStretching-$version-win-x64.zip"
        Compress-Archive -LiteralPath $destination -DestinationPath $zip -Force -CompressionLevel Optimal
        $hash = Get-FileHash -LiteralPath $zip -Algorithm SHA256
        "$($hash.Hash.ToLowerInvariant())  $(Split-Path -Leaf $zip)" | Set-Content -LiteralPath "$zip.sha256" -Encoding Ascii
        $hash | Format-List
    }
}
finally { Pop-Location }
