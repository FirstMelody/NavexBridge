param(
    [Parameter(Mandatory)][string]$NavexDir,
    [string]$DalamudDir = $(if ($env:DALAMUD_HOME) { $env:DALAMUD_HOME } else { "$env:APPDATA\XIVLauncherCN\addon\Hooks\dev" })
)
$ErrorActionPreference = 'Stop'
$NavexDir = (Resolve-Path -LiteralPath $NavexDir).Path
$DalamudDir = (Resolve-Path -LiteralPath $DalamudDir).Path
$oldHttp = $env:HTTP_PROXY
$oldHttps = $env:HTTPS_PROXY
Push-Location -LiteralPath $PSScriptRoot
try {
    if (!$env:CI -and !$env:HTTP_PROXY) { $env:HTTP_PROXY = 'http://127.0.0.1:10808' }
    if (!$env:CI -and !$env:HTTPS_PROXY) { $env:HTTPS_PROXY = 'http://127.0.0.1:10808' }
    dotnet build NavexBridge.slnx -c Release -warnaserror "-p:DalamudDir=$DalamudDir"
    if ($LASTEXITCODE) { throw 'Build failed' }
    dotnet tests/bin/Release/net10.0-windows/NavexBridge.Tests.dll $NavexDir $DalamudDir
    if ($LASTEXITCODE) { throw 'Integration tests failed' }

    $out = 'src/bin/Release/net10.0-windows'
    $manifest = Get-Content "$out/vnavmesh.json" -Raw -Encoding utf8 | ConvertFrom-Json
    $assembly = [Reflection.AssemblyName]::GetAssemblyName((Resolve-Path "$out/vnavmesh.dll").Path)
    if ($assembly.Name -cne $manifest.InternalName -or $manifest.Name -cne 'vnavmesh' -or
        $assembly.Version.ToString() -ne $manifest.AssemblyVersion) { throw 'Manifest mismatch' }
    New-Item -ItemType Directory -Force -Path artifacts | Out-Null
    $package = "artifacts/NavexBridge-$($assembly.Version).zip"
    Compress-Archive -LiteralPath "$out/vnavmesh.dll","$out/vnavmesh.json" -DestinationPath $package -Force
    $download = "$($manifest.RepoUrl)/releases/download/v$($assembly.Version)/NavexBridge-$($assembly.Version).zip"
    $manifest | Add-Member NoteProperty DownloadLinkInstall $download
    $manifest | Add-Member NoteProperty DownloadLinkUpdate $download
    $manifest | Add-Member NoteProperty LastUpdate ([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())
    $json = ConvertTo-Json -InputObject @($manifest) -Depth 5
    [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'artifacts/pluginmaster.json'), $json)
    Get-Item -LiteralPath $package | Select-Object FullName,Length
}
finally {
    Pop-Location
    $env:HTTP_PROXY = $oldHttp
    $env:HTTPS_PROXY = $oldHttps
}
