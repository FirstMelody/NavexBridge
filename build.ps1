param(
    [Parameter(Mandatory)][string]$NavexDir,
    [string]$DalamudDir = $(if ($env:DALAMUD_HOME) { $env:DALAMUD_HOME } else { "$env:APPDATA\XIVLauncherCN\addon\Hooks\dev" }),
    [string]$SqPackDir
)
$ErrorActionPreference = 'Stop'
$NavexDir = (Resolve-Path -LiteralPath $NavexDir).Path
$DalamudDir = (Resolve-Path -LiteralPath $DalamudDir).Path
if ($SqPackDir) { $SqPackDir = (Resolve-Path -LiteralPath $SqPackDir).Path }
$oldHttp = $env:HTTP_PROXY
$oldHttps = $env:HTTPS_PROXY
Push-Location -LiteralPath $PSScriptRoot
try {
    if (!$env:CI -and !$env:HTTP_PROXY) { $env:HTTP_PROXY = 'http://127.0.0.1:10808' }
    if (!$env:CI -and !$env:HTTPS_PROXY) { $env:HTTPS_PROXY = 'http://127.0.0.1:10808' }
    dotnet build NavexBridge.slnx -c Release -warnaserror "-p:DalamudDir=$DalamudDir"
    if ($LASTEXITCODE) { throw 'Build failed' }
    $testArgs = @($NavexDir, $DalamudDir)
    if ($SqPackDir) { $testArgs += $SqPackDir }
    dotnet tests/bin/Release/net10.0-windows/NavexBridge.Tests.dll @testArgs
    if ($LASTEXITCODE) { throw 'Integration tests failed' }

    New-Item -ItemType Directory -Force -Path artifacts | Out-Null
    $plugins = @(
        @{ Name = 'vnavmesh'; Project = 'src'; Package = 'NavexBridge'; Tag = 'v' }
        @{ Name = 'MappingTheRealm'; Project = 'mtr'; Package = 'NavexBridge-MTR'; Tag = 'mtr-v' }
    )
    $entries = foreach ($plugin in $plugins) {
        $name = $plugin.Name
        $out = "$($plugin.Project)/bin/Release/net10.0-windows"
        $manifest = Get-Content "$out/$name.json" -Raw -Encoding utf8 | ConvertFrom-Json
        $assembly = [Reflection.AssemblyName]::GetAssemblyName((Resolve-Path "$out/$name.dll").Path)
        if ($assembly.Name -cne $name -or $manifest.InternalName -cne $name -or $manifest.Name -cne $name -or
            $assembly.Version.ToString() -ne $manifest.AssemblyVersion) { throw "Manifest mismatch for $name" }
        $file = "$($plugin.Package)-$($assembly.Version).zip"
        $package = "artifacts/$file"
        Compress-Archive -LiteralPath "$out/$name.dll","$out/$name.json" -DestinationPath $package -Force
        $download = "$($manifest.RepoUrl)/releases/download/$($plugin.Tag)$($assembly.Version)/$file"
        $manifest | Add-Member NoteProperty DownloadLinkInstall $download
        $manifest | Add-Member NoteProperty DownloadLinkUpdate $download
        $manifest | Add-Member NoteProperty LastUpdate ([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())
        Write-Host "Built $package"
        $manifest
    }
    $json = ConvertTo-Json -InputObject @($entries) -Depth 5
    [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'artifacts/pluginmaster.json'), $json)
    & (Join-Path $PSScriptRoot 'tests/ReleaseChecks.ps1') -Artifacts (Join-Path $PSScriptRoot 'artifacts')
}
finally {
    Pop-Location
    $env:HTTP_PROXY = $oldHttp
    $env:HTTPS_PROXY = $oldHttps
}
