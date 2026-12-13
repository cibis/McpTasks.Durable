# Shared helpers of the release scripts (CLD-029 to CLD-036). Dot-source it: . "$PSScriptRoot/ReleaseCommon.ps1"
# Windows PowerShell 5.1 and PowerShell 7. Nothing here touches the network.

# The lowest version the release pipeline accepts (CLD-030). It is only ever RAISED, here and nowhere else:
# the first public release was 1.0.0-preview.1, and nothing below it (0.x, 1.0.0-alpha.*, 1.0.0-beta.*,
# 1.0.0-preview.0) may be tagged or published. Raise it by editing this one line in a reviewed change.
$script:MinimumReleaseVersion = '1.0.0-preview.1'

# The ONE list of release packages, in dependency order (core first, then the provider-style packages: the
# two stores and the signal broker, each depending on the core with the exact range [version]; the suite last).
# The release ships these five. Every one carries a symbols package (snupkg).
$script:PackageIds = @(
    'McpTasks.Durable',
    'McpTasks.Durable.PostgreSql',
    'McpTasks.Durable.SqlServer',
    'McpTasks.Durable.AzureServiceBus',
    'McpTasks.Conformance'
)
# The packages that depend on the core with the exact range [version] (CLD-035).
$script:ProviderPackageIds = @(
    'McpTasks.Durable.PostgreSql',
    'McpTasks.Durable.SqlServer',
    'McpTasks.Durable.AzureServiceBus'
)
# Packages deferred to a later preview. Currently EMPTY on purpose. The template package 'McpTasks.Templates'
# is not released yet (REF-001 deferred; its project is IsPackable=false). To re-enable it: make the project
# packable (reference module), add the id to $script:PackageIds above (last; no symbols package, so leave it out
# of $script:SymbolPackageIds), and restore the template steps in release.yml, Test-Packages.ps1 and
# Test-ReleaseScripts.ps1.
$script:DeferredPackageIds = @()
# The packages that carry a symbols package (snupkg): all of them.
$script:SymbolPackageIds = @($script:PackageIds)

# SemVer 2.0.0, the official expression. Build metadata is parsed but refused for releases.
$script:SemVerPattern = '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?(?:\+([0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?$'

# Returns $null when the text is not strict SemVer 2.0.0.
function ConvertFrom-SemVer([string]$Text) {
    if ([string]::IsNullOrEmpty($Text)) { return $null }
    $m = [regex]::Match($Text, $script:SemVerPattern)
    if (-not $m.Success) { return $null }
    $pre = @()
    if ($m.Groups[4].Success) { $pre = @($m.Groups[4].Value.Split('.')) }
    return [pscustomobject]@{
        Text       = $Text
        Major      = $m.Groups[1].Value
        Minor      = $m.Groups[2].Value
        Patch      = $m.Groups[3].Value
        PreRelease = $pre
        HasBuild   = $m.Groups[5].Success
    }
}

# Numeric strings without leading zeros: longer is greater, else ordinal. No overflow, any length.
function Compare-NumericText([string]$A, [string]$B) {
    if ($A.Length -ne $B.Length) { return [math]::Sign($A.Length - $B.Length) }
    return [math]::Sign([string]::CompareOrdinal($A, $B))
}

# SemVer 2.0.0 precedence (build metadata ignored). Returns -1, 0 or 1.
function Compare-SemVer($A, $B) {
    foreach ($part in 'Major', 'Minor', 'Patch') {
        $c = Compare-NumericText $A.$part $B.$part
        if ($c -ne 0) { return $c }
    }
    $pa = @($A.PreRelease); $pb = @($B.PreRelease)
    if ($pa.Count -eq 0 -and $pb.Count -eq 0) { return 0 }
    if ($pa.Count -eq 0) { return 1 }     # a release is greater than any of its prereleases
    if ($pb.Count -eq 0) { return -1 }
    $n = [math]::Min($pa.Count, $pb.Count)
    for ($i = 0; $i -lt $n; $i++) {
        $x = $pa[$i]; $y = $pb[$i]
        $xn = $x -match '^\d+$'; $yn = $y -match '^\d+$'
        if ($xn -and $yn) { $c = Compare-NumericText $x $y }
        elseif ($xn) { $c = -1 }          # numeric identifiers are lower than alphanumeric ones
        elseif ($yn) { $c = 1 }
        else { $c = [math]::Sign([string]::CompareOrdinal($x, $y)) }
        if ($c -ne 0) { return $c }
    }
    return [math]::Sign($pa.Count - $pb.Count)
}

# Pure. Throws unless $Text is a strict SemVer at or above the minimum release version.
function Assert-ReleaseVersion([string]$Text) {
    $v = ConvertFrom-SemVer $Text
    if ($null -eq $v) { throw "'$Text' is not a strict SemVer 2.0.0 version (major.minor.patch[-prerelease], no leading zeros)." }
    if ($v.HasBuild) { throw "'$Text' has build metadata (+...): not allowed for a release." }
    $min = ConvertFrom-SemVer $script:MinimumReleaseVersion
    if ((Compare-SemVer $v $min) -lt 0) {
        throw "'$Text' is lower than the minimum release version $($script:MinimumReleaseVersion): nothing below it may be released."
    }
    return $v
}
