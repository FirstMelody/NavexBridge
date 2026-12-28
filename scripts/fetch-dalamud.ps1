param(
    [Parameter(Mandatory)][string]$Destination,
    [string]$BaseUrl = 'https://dalamud-dis.atmoomen.top'
)

# Downloads the Dalamud CN build named by $BaseUrl/RELEASE and checks every file listed in its hashes.json.
# Runs on Windows PowerShell 5.1 and PowerShell 7.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

function Save-Remote([string]$Uri, [string]$OutFile) {
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-WebRequest -Uri $Uri -OutFile $OutFile -UseBasicParsing
            return
        }
        catch {
            if ($attempt -ge 3) { throw "Could not download ${Uri}: $($_.Exception.Message)" }
            Start-Sleep -Seconds (2 * $attempt)
        }
    }
}

New-Item -ItemType Directory -Path $Destination -Force | Out-Null
$Destination = (Resolve-Path -LiteralPath $Destination).Path

$releaseFile = Join-Path $Destination 'RELEASE'
Save-Remote "$BaseUrl/RELEASE" $releaseFile
$release = (Get-Content -LiteralPath $releaseFile -Raw).Trim()
if ($release -notmatch '^[0-9]{2}-[0-9]{2}-[0-9]{2}-[0-9]{2}$') {
    throw "Unexpected Dalamud CN release name '$release'."
}

$archive = Join-Path $Destination "dalamud-$release.7z"
$hashFile = Join-Path $Destination "dalamud-$release.hashes.json"
$libPath = Join-Path $Destination $release
Save-Remote "$BaseUrl/$release/latest.7z" $archive
Save-Remote "$BaseUrl/$release/hashes.json" $hashFile

if (Test-Path -LiteralPath $libPath) { Remove-Item -LiteralPath $libPath -Recurse -Force }
New-Item -ItemType Directory -Path $libPath | Out-Null
tar.exe -xf $archive -C $libPath
if ($LASTEXITCODE -ne 0) { throw "Could not extract Dalamud CN $release." }

$hashes = Get-Content -LiteralPath $hashFile -Raw -Encoding UTF8 | ConvertFrom-Json
$entries = @($hashes.PSObject.Properties)
if (!($entries | Where-Object Name -eq 'Dalamud.dll')) { throw "hashes.json for $release does not list Dalamud.dll." }
foreach ($entry in $entries) {
    $file = Join-Path $libPath $entry.Name
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Dalamud CN $release is missing $($entry.Name)." }
    if ((Get-FileHash -LiteralPath $file -Algorithm MD5).Hash -ne $entry.Value) {
        throw "Dalamud CN $release file $($entry.Name) does not match hashes.json."
    }
}

if ($env:GITHUB_ENV) {
    "DALAMUD_LIB_PATH=$libPath" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
    "DALAMUD_CN_RELEASE=$release" | Out-File -FilePath $env:GITHUB_ENV -Append -Encoding utf8
}
if ($env:GITHUB_STEP_SUMMARY) {
    "Dalamud CN: ``$release`` ($($entries.Count) files verified)" | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}
Write-Output "Dalamud CN $release verified at $libPath"
