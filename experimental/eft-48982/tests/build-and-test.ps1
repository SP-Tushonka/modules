param(
    [string]$Dotnet = 'dotnet',
    [Parameter(Mandatory)][string]$IcedAssembly,
    [switch]$BuildOnly
)

$ErrorActionPreference = 'Stop'
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$vs) {
    throw 'Visual Studio with the x64 C compiler is required.'
}
$vcRoot = Get-ChildItem -LiteralPath (Join-Path $vs 'VC/Tools/MSVC') -Directory |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$vcBin = Join-Path $vcRoot.FullName 'bin/Hostx64/x64'
$cl = Join-Path $vcBin 'cl.exe'
$ml64 = Join-Path $vcBin 'ml64.exe'
$link = Join-Path $vcBin 'link.exe'
$lib = Join-Path $vcBin 'lib.exe'
$configuration = 'Release'
$output = Join-Path $PSScriptRoot "bin/$configuration/net10.0"
$project = Join-Path $PSScriptRoot 'ExportAliasFixture.csproj'
$object = Join-Path $output 'fixture.obj'

$previousProcessorCount = $env:DOTNET_PROCESSOR_COUNT
try {
    $env:DOTNET_PROCESSOR_COUNT = '1'
    & $Dotnet build $project -c $configuration -m:1 --disable-build-servers -p:NuGetAudit=false -p:UseSharedCompilation=false "-p:IcedAssembly=$IcedAssembly"
    if ($LASTEXITCODE -ne 0) { throw "Managed fixture build failed with exit code $LASTEXITCODE." }
    & $cl /nologo /c /W4 /WX /GS- /Zl "/Fo$object" (Join-Path $PSScriptRoot 'fixture.c')
    if ($LASTEXITCODE -ne 0) { throw "Native fixture compilation failed with exit code $LASTEXITCODE." }
    $definition = Join-Path $PSScriptRoot 'fixture.def'
    $fixtures = [ordered]@{
        'owned_export_alias_fixture' = '0x180000000'
        'owned_retained_fixture' = '0x201000000'
    }
    foreach ($fixture in $fixtures.GetEnumerator()) {
        $library = Join-Path $output ($fixture.Key + '.dll')
        & $link /nologo /DLL /NOENTRY /NODEFAULTLIB /INCREMENTAL:NO /MACHINE:X64 /DYNAMICBASE:NO "/BASE:$($fixture.Value)" "/DEF:$definition" "/OUT:$library" $object
        if ($LASTEXITCODE -ne 0) { throw "Native fixture linking failed with exit code $LASTEXITCODE." }
    }
    $definition = Join-Path $PSScriptRoot 'forwarded.def'
    $library = Join-Path $output 'owned_forwarder_fixture.lib'
    $export = Join-Path $output 'owned_forwarder_fixture.exp'
    $forwarder = Join-Path $output 'owned_forwarder_fixture.dll'
    & $lib /nologo /MACHINE:X64 "/DEF:$definition" "/OUT:$library"
    if ($LASTEXITCODE -ne 0) { throw "Forwarder fixture export generation failed with exit code $LASTEXITCODE." }
    & $link /nologo /DLL /NOENTRY /NODEFAULTLIB /INCREMENTAL:NO /MACHINE:X64 "/OUT:$forwarder" $export
    if ($LASTEXITCODE -ne 0) { throw "Forwarder fixture linking failed with exit code $LASTEXITCODE." }
    $definition = Join-Path $PSScriptRoot 'adapter.def'
    $adapter = Join-Path $output 'owned_adapter_fixture.dll'
    $prologue = Join-Path $output 'prologue-fixture.obj'
    & $ml64 /nologo /c /W3 /WX "/Fo$prologue" (Join-Path $PSScriptRoot 'prologue-fixture.asm')
    if ($LASTEXITCODE -ne 0) { throw "Prologue fixture assembly failed with exit code $LASTEXITCODE." }
    & $link /nologo /DLL /NOENTRY /NODEFAULTLIB /INCREMENTAL:NO /MACHINE:X64 "/DEF:$definition" "/OUT:$adapter" $object $prologue
    if ($LASTEXITCODE -ne 0) { throw "Adapter fixture linking failed with exit code $LASTEXITCODE." }
    if (!$BuildOnly) {
        $info = [Diagnostics.ProcessStartInfo]::new()
        $info.FileName = $Dotnet
        $info.ArgumentList.Add((Join-Path $output 'ExportAliasFixture.dll'))
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $child = [Diagnostics.Process]::Start($info)
        try {
            $stdout = $child.StandardOutput.ReadToEndAsync()
            $stderr = $child.StandardError.ReadToEndAsync()
            if (!$child.WaitForExit(60000)) {
                $child.Kill($true)
                $child.WaitForExit()
                throw 'Native fixture exceeded its 60-second lifetime.'
            }
            $stdout.GetAwaiter().GetResult()
            $errors = $stderr.GetAwaiter().GetResult()
            if ($errors) { Write-Warning $errors }
            if ($child.ExitCode -ne 0) { throw "Fixture tests failed with exit code $($child.ExitCode)." }
        } finally { $child.Dispose() }
    }
}
finally {
    $env:DOTNET_PROCESSOR_COUNT = $previousProcessorCount
}
