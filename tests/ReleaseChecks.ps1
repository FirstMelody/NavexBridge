param([Parameter(Mandatory)][string]$Artifacts)
$ErrorActionPreference = 'Stop'
$publish = Join-Path $PSScriptRoot '../scripts/publish.ps1'
$catalog = Get-Content -LiteralPath (Join-Path $Artifacts 'pluginmaster.json') -Raw -Encoding utf8
$entries = $catalog | ConvertFrom-Json
if ($entries.Count -ne 2 -or $entries[0].InternalName -cne 'vnavmesh' -or
    $entries[1].InternalName -cne 'MappingTheRealm') { throw 'Unexpected catalog order' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($entry in $entries) {
    $file = [IO.Path]::GetFileName($entry.DownloadLinkInstall)
    $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $Artifacts $file))
    try {
        $name = $entry.InternalName
        if ($archive.Entries.Count -ne 2 -or !$archive.GetEntry("$name.dll").Length -or
            !$archive.GetEntry("$name.json").Length) { throw "Invalid archive $file" }
    } finally {
        $archive.Dispose()
    }
}

# Every preview uses a local fixture. No GitHub token, API access or publication.
$previous = [IO.Path]::GetTempFileName()
function Get-TestReleasePlan([object[]]$Items) {
    [IO.File]::WriteAllText($previous, (ConvertTo-Json -InputObject $Items -Depth 8))
    & $publish -Artifacts $Artifacts -PreviousFile $previous
}
try {
    $legacy, $mtr = $entries
    $legacy.LastUpdate = 123
    $mtr.LastUpdate = 456
    if (@(Get-TestReleasePlan $entries).Count) { throw 'Unchanged versions must not publish' }
    $first = @(Get-TestReleasePlan @($legacy))
    $firstItems = $first[0].Catalog | ConvertFrom-Json
    if ($first.Count -ne 1 -or $first[0].Tag -cne "mtr-v$($mtr.AssemblyVersion)" -or
        $firstItems.Count -ne 2 -or $firstItems[0].LastUpdate -ne 123) {
        throw 'First MTR publication changed the legacy entry'
    }
    $older = $catalog | ConvertFrom-Json
    $older[0].AssemblyVersion = '0.0.0.1'
    $older[1].AssemblyVersion = '0.0.0.1'
    $single = @(Get-TestReleasePlan @($older[0], $mtr))
    if ($single.Count -ne 1 -or $single[0].Tag -cne "v$($legacy.AssemblyVersion)" -or
        ($single[0].Catalog | ConvertFrom-Json)[1].LastUpdate -ne 456) {
        throw 'Legacy-only publication changed the MTR entry'
    }
    $both = @(Get-TestReleasePlan $older)
    if ($both.Count -ne 2 -or ($both[0].Catalog | ConvertFrom-Json)[1].AssemblyVersion -ne '0.0.0.1' -or
        ($both[1].Catalog | ConvertFrom-Json)[1].AssemblyVersion -ne $mtr.AssemblyVersion) {
        throw 'Combined publication exposed an unpublished package'
    }
    $older[1].AssemblyVersion = '9999.0.0.0'
    try {
        Get-TestReleasePlan $older | Out-Null
        throw 'Rollback was accepted'
    } catch {
        if ($_.Exception.Message -notlike 'Refusing rollback*') { throw }
    }
    Write-Host 'PASS independent ZIPs, first MTR release, single and dual updates, no-op and rollback'
} finally {
    Remove-Item -LiteralPath $previous -Force
}
