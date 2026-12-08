#Requires -Version 7.0

param(
    [Parameter(Mandatory)]
    [string]$ReleaseTag,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../src/QuickAI/AppPackages/Store')
)

$ErrorActionPreference = 'Stop'
if ($ReleaseTag -cnotmatch '\Av(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\.(0|[1-9][0-9]{0,4})\z') {
    throw 'Use a release tag in the form vX.Y.Z, such as v0.1.0.'
}

# Keep the Store major version positive and preserve the ordering of release tags.
$major = 1 + [int]$Matches[1]
$minor = [int]$Matches[2]
$patch = [int]$Matches[3]
if ($major -gt 65535 -or $minor -gt 65535 -or $patch -gt 65535) {
    throw 'The release tag exceeds the Windows package version limits.'
}
$version = "$major.$minor.$patch.0"

$repository = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repository 'src/QuickAI/QuickAI.csproj'
$manifestPath = Join-Path $repository 'src/QuickAI/Package.appxmanifest'
$makeAppx = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin/10.0.26100.0/x64/makeappx.exe'
if (!(Test-Path -LiteralPath $makeAppx -PathType Leaf)) {
    throw 'MakeAppx from Windows SDK 10.0.26100.0 is required. Run the Package MSIX workflow to build on GitHub Actions.'
}

function Read-PackageXml([string]$ArchivePath, [string]$EntryName) {
    $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
    try {
        $entry = $archive.GetEntry($EntryName)
        if (!$entry) { throw "Missing $EntryName in $ArchivePath." }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { [xml]$reader.ReadToEnd() }
        finally { $reader.Dispose() }
    }
    finally { $archive.Dispose() }
}

$output = [IO.Path]::GetFullPath($OutputDirectory)
$staging = [IO.Directory]::CreateTempSubdirectory('quickai-msix-').FullName
Push-Location $repository
try {
    [xml]$manifest = Get-Content -LiteralPath $manifestPath -Raw
    $identity = $manifest.Package.Identity
    $identity.Version = $version
    $releaseManifest = Join-Path $staging 'Package.appxmanifest'
    $manifest.Save($releaseManifest)
    $bundleInputs = Join-Path $staging 'bundle-inputs'
    New-Item -ItemType Directory -Path $bundleInputs | Out-Null

    $platforms = @('x64', 'ARM64')
    foreach ($platform in $platforms) {
        $architecture = $platform.ToLowerInvariant()
        $packageOutput = Join-Path $staging $platform
        & dotnet build $project -c Release "-p:Platform=$platform" `
            -p:GenerateAppxPackageOnBuild=true -p:UapAppxPackageBuildMode=SideloadOnly `
            -p:AppxBundle=Never -p:AppxPackageSigningEnabled=false -p:GenerateTemporaryStoreCertificate=false `
            "-p:QuickAIReleaseManifest=$releaseManifest" "-p:AppxPackageDir=$packageOutput/"
        if ($LASTEXITCODE -ne 0) { throw "MSIX build failed for $platform ($LASTEXITCODE)." }

        $packages = @(Get-ChildItem -LiteralPath $packageOutput -Recurse -File -Filter '*.msix')
        if ($packages.Count -ne 1) { throw "Expected one MSIX for $platform. Found $($packages.Count)." }
        $package = $packages[0]
        $packagedManifest = (Read-PackageXml $package.FullName 'AppxManifest.xml').Package
        $actual = $packagedManifest.Identity
        if ($actual.Name -cne $identity.Name -or $actual.Publisher -cne $identity.Publisher -or
            $actual.Version -ne $version -or $actual.ProcessorArchitecture -ne $architecture) {
            throw "Unexpected identity, version, or architecture in $($package.Name)."
        }
        if ($packagedManifest.Properties.DisplayName -cne $manifest.Package.Properties.DisplayName -or
            $packagedManifest.Properties.PublisherDisplayName -cne $manifest.Package.Properties.PublisherDisplayName) {
            throw "Unexpected product or publisher display name in $($package.Name)."
        }
        Copy-Item -LiteralPath $package.FullName -Destination (Join-Path $bundleInputs "QuickAI_${version}_$architecture.msix")
    }

    $bundleName = "QuickAI_${version}_x64-arm64.msixbundle"
    $bundlePath = Join-Path $staging $bundleName
    & $makeAppx bundle /d $bundleInputs /bv $version /p $bundlePath
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx bundle failed ($LASTEXITCODE)." }

    $bundle = (Read-PackageXml $bundlePath 'AppxMetadata/AppxBundleManifest.xml').Bundle
    $applications = @($bundle.Packages.Package | Where-Object { $_.Type -eq 'application' })
    $architectures = ($applications.Architecture | Sort-Object) -join ','
    if ($bundle.Identity.Name -cne $identity.Name -or $bundle.Identity.Publisher -cne $identity.Publisher -or
        $bundle.Identity.Version -ne $version -or $architectures -ne 'arm64,x64') {
        throw 'Unexpected identity, version, or architecture in the MSIX bundle.'
    }

    [IO.Directory]::CreateDirectory($output) | Out-Null
    Copy-Item -LiteralPath $bundlePath -Destination (Join-Path $output $bundleName)
    Write-Host "Store bundle: $(Join-Path $output $bundleName)"
}
finally {
    Pop-Location
    [IO.Directory]::Delete($staging, $true)
}
