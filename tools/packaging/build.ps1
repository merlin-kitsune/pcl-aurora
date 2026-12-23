#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Debug','Release')][string]$Configuration,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{40}\z')][string]$Revision,
    [switch]$Official,
    [string]$PackageDirectory,
    [string]$MSBuild = 'msbuild'
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../../Plain Craft Launcher 2' -Resolve
$client = ''
$curse = ''
if ($Official) {
    if ($Configuration -ne 'Release') { throw 'Official builds require Release.' }
    $client = [string]$env:CLIENT_ID
    $curse = [string]$env:CURSEFORGE_API_KEY
    if ($client -ne '' -and $client -cnotmatch '\A[A-Za-z0-9_-]+\z') {
        throw 'Invalid CLIENT_ID override.'
    }
    # Only printable ASCII without quotes may enter the VB literal. Dollar signs are literal.
    if ($curse -ne '' -and ($curse -cnotmatch '\A[!#-~]+\z' -or [string]::IsNullOrWhiteSpace($curse))) {
        throw 'Invalid CURSEFORGE_API_KEY override.'
    }
}

# Use the same public PCL application ID as local builds unless explicitly overridden.
$clientExpression = if ($client) { '"' + $client + '"' } else { 'ModBase.PclMicrosoftClientId' }

# Never interpolate secrets into YAML, a command line or a tracked source file.
$tempFile = Join-Path ([IO.Path]::GetTempPath()) ("Aurora-" + [guid]::NewGuid().ToString('N') + '.vb')
$exe = Join-Path $project "obj/$Configuration/Plain Craft Launcher 2.exe"
$originalClient = $env:CLIENT_ID
$originalCurse = $env:CURSEFORGE_API_KEY
try {
    $env:CLIENT_ID = $null
    $env:CURSEFORGE_API_KEY = $null
    @"
Friend Module AuroraBuild
    Friend Const Revision As String = "$Revision"
    Friend Const MicrosoftClientId As String = $clientExpression
    Friend Const CurseForgeKey As String = "$curse"
End Module
"@ | Set-Content -LiteralPath $tempFile -Encoding utf8NoBOM
    & $MSBuild (Join-Path $project 'Plain Craft Launcher 2.vbproj') '-nologo' '-nr:false' '-v:minimal' "-p:Configuration=$Configuration" "-p:AuroraBuildFile=$tempFile"
    if ($LASTEXITCODE -ne 0) { throw 'MSBuild failed.' }
    $image = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
    $build = $image.GetType('PCL.AuroraBuild', $true)
    $base = $image.GetType('PCL.ModBase', $true)
    if (-not $client) {
        $client = $base.GetField('PclMicrosoftClientId', 'NonPublic,Public,Static').GetRawConstantValue()
        if ([guid]::ParseExact($client, 'D') -eq [guid]::Empty) {
            throw 'Invalid default PCL Microsoft client ID.'
        }
    }
    if (-not $curse) {
        $defaultCurseBase64 = $base.GetField('PclCurseForgeKeyBase64', 'NonPublic,Public,Static').GetRawConstantValue()
        $decodedCurse = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($defaultCurseBase64))
        if ([string]::IsNullOrWhiteSpace($decodedCurse) -or $decodedCurse -cnotmatch '\A[\x21-\x7E]+\z') {
            throw 'Invalid default PCL CurseForge key.'
        }
    }
    $expected = @{Revision=$Revision; MicrosoftClientId=$client; CurseForgeKey=$curse}
    foreach ($name in $expected.Keys) {
        $actual = $build.GetField($name, 'NonPublic,Public,Static').GetRawConstantValue()
        if ($actual -cne $expected[$name]) { throw "EXE verification failed for $name." }
    }
    if ($PackageDirectory) {
        if ($Configuration -ne 'Release') { throw 'Only Release can be packaged.' }
        $version = $image.GetName().Version.ToString()
        $file = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
        $display = $base.GetField('VersionBaseName', 'NonPublic,Public,Static').GetRawConstantValue()
        if ($file.FileVersion -ne $version -or $display -ne $version -or $file.ProductName -ne 'PCL Aurora') {
            throw 'Inconsistent product or version in launcher EXE.'
        }
        if ($Official -and $env:GITHUB_REF -like 'refs/tags/v*' -and $env:GITHUB_REF -ne "refs/tags/v$version") {
            throw 'The tag does not match the launcher version.'
        }
        # Require a new folder, so a rehearsal cannot overwrite the current release.
        $output = (New-Item -ItemType Directory -Path $PackageDirectory -ErrorAction Stop).FullName
        $primary = Join-Path $output "PCL2-Aurora-$version.zip"
        Compress-Archive -LiteralPath $exe -DestinationPath $primary
        $package = [IO.Compression.ZipFile]::OpenRead($primary)
        try {
            if ($package.Entries.Count -ne 1 -or $package.Entries[0].FullName -cne 'Plain Craft Launcher 2.exe') {
                throw 'Unexpected launcher archive layout.'
            }
            $stream = $package.Entries[0].Open()
            try {
                if ((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash -LiteralPath $exe).Hash) {
                    throw 'Packaged launcher differs from verified build.'
                }
            } finally { $stream.Dispose() }
        } finally { $package.Dispose() }
        foreach ($aliasName in @("PCL2-Reborn-$version.zip", '最新正式版.zip')) {
            Copy-Item -LiteralPath $primary -Destination (Join-Path $output $aliasName)
        }
        Get-ChildItem -LiteralPath $output -Filter '*.zip' | Get-FileHash | ForEach-Object {
            $_.Hash.ToLowerInvariant() + '  ' + [IO.Path]::GetFileName($_.Path)
        } | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding utf8NoBOM
    }
    Write-Host "Verified Aurora $Configuration build at $Revision (official=$($Official.IsPresent))."
} finally {
    $env:CLIENT_ID = $originalClient
    $env:CURSEFORGE_API_KEY = $originalCurse
    Remove-Item -LiteralPath $tempFile -Force -ErrorAction SilentlyContinue
}
