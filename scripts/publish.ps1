# PowerShell 7. Publish only changed versions. Each GitHub release contains a
# self-consistent catalog, even if the two packages change in the same commit.
[CmdletBinding(DefaultParameterSetName = 'Preview')]
param(
    [string]$Artifacts = (Join-Path $PSScriptRoot '../artifacts'),
    [Parameter(ParameterSetName = 'Publish', Mandatory)][switch]$Publish,
    [Parameter(ParameterSetName = 'Preview')][string]$PreviousFile
)
$ErrorActionPreference = 'Stop'
$repo = 'FirstMelody/NavexBridge'
$plugins = [ordered]@{
    vnavmesh = @{ Tag = 'v'; Package = 'NavexBridge' }
    MappingTheRealm = @{ Tag = 'mtr-v'; Package = 'NavexBridge-MTR' }
}
$build = Get-Content -LiteralPath (Join-Path $Artifacts 'pluginmaster.json') -Raw -Encoding utf8 | ConvertFrom-Json
if ($build.Count -ne $plugins.Count) { throw 'Unexpected build catalog' }
if ($PreviousFile) {
    $previous = Get-Content -LiteralPath $PreviousFile -Encoding utf8 -Raw
} else {
    $previous = gh release download -R $repo --pattern pluginmaster.json --output -
    if ($LASTEXITCODE) { throw 'Cannot read the previous release catalog' }
}
$live = [ordered]@{}
foreach ($entry in ($previous | ConvertFrom-Json)) {
    $name = $entry.InternalName
    if (!$plugins.Contains($name) -or $live.Contains($name)) { throw "Duplicate or unknown plugin $name" }
    $live[$name] = $entry
}
if (!$live.Contains('vnavmesh')) { throw 'Missing published vnavmesh entry' }

$releases = foreach ($name in $plugins.Keys) {
    $items = @($build | Where-Object InternalName -CEQ $name)
    if ($items.Count -ne 1) { throw "Expected one entry for $name" }
    $entry = $items[0]
    $version = $entry.AssemblyVersion
    if ($version -notmatch '^[0-9]+(\.[0-9]+){3}$') { throw "Invalid version for $name" }
    $tag = $plugins[$name].Tag + $version
    $file = "$($plugins[$name].Package)-$version.zip"
    $url = "https://github.com/$repo/releases/download/$tag/$file"
    if ($entry.Name -cne $name -or $entry.DownloadLinkInstall -cne $url -or $entry.DownloadLinkUpdate -cne $url) {
        throw "Unexpected package URL or plugin name for $name"
    }
    if ($live.Contains($name)) {
        $old = $live[$name].AssemblyVersion
        if ([version]$old -gt [version]$version) { throw "Refusing rollback of $name from $old to $version" }
        if ($old -eq $version) {
            Write-Verbose "Keeping published $name $old"
            continue
        }
    }
    $zip = Get-Item -LiteralPath (Join-Path $Artifacts $file)
    if (!$zip.Length) { throw "Empty package $file" }
    $live[$name] = $entry
    [pscustomobject]@{
        Tag = $tag
        Title = "$($plugins[$name].Package) $version"
        Archive = $zip.FullName
        Notes = "需要 Navex。请先卸载原版 $name，再安装对应的 NavexBridge。安装说明见 https://github.com/$repo#安装"
        Catalog = ConvertTo-Json -InputObject @($live.Values) -Depth 8
    }
}
foreach ($release in $releases) {
    if (!$Publish) { $release; continue }
    Write-Host "New release $($release.Tag) from $($release.Archive)"
    $head = gh api "repos/$repo/commits/main" --jq .sha
    if ($LASTEXITCODE -or !$head) { throw 'Could not read main' }
    if ($head -cne $env:GITHUB_SHA) { Write-Host 'Skipping outdated commit.'; return }
    $catalog = Join-Path $Artifacts 'pluginmaster.json'
    Set-Content -LiteralPath $catalog -Encoding utf8NoBOM -Value $release.Catalog
    gh release create $release.Tag $release.Archive $catalog -R $repo --target $head --latest --title $release.Title --notes $release.Notes
    if ($LASTEXITCODE) { throw "Release failed for $($release.Tag)" }
}
