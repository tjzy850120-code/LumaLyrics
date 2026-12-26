param([switch]$Test, [switch]$Benchmark, [switch]$Preview)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$dotnet = Join-Path $PSScriptRoot '.sdk\dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) {
    $dotnet = (Get-Command dotnet.exe).Source
} else {
    $env:DOTNET_CLI_HOME = "$PSScriptRoot\.build"
    $env:NUGET_PACKAGES = "$PSScriptRoot\.build\packages"
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$project = 'src\LumaLyrics.csproj'
$flags = @('-r','win-x64','--self-contained','true','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:UseSharedCompilation=false')
if (Test-Path -LiteralPath "$PSScriptRoot\.sdk\offline") {
    $flags += "-p:RestoreSources=$PSScriptRoot\.sdk\offline"
}
if ($Test -or $Benchmark) {
    & $dotnet build $project -c Debug @flags
    if ($LASTEXITCODE) { throw 'Debug build failed' }
    $binary = 'src\bin\Debug\net10.0-windows10.0.19041.0\win-x64\LumaLyrics.exe'
    $folders = @()
    if ($Test) { $folders += '.build\verify' }
    if ($Benchmark) { $folders += '.build\bench' }
    foreach ($folder in $folders) {
        $result = Start-Process -FilePath $binary -ArgumentList '--verify',$folder -PassThru -Wait -WindowStyle Hidden
        Get-Content (Join-Path $folder 'test.log')
        if ($result.ExitCode) { throw 'Verification failed' }
    }
    if ($Benchmark -and !$Test) { return }
}
$output = 'dist'
if ($Preview) {
    $output = 'dist\words-preview'
    $version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
    $flags += "-p:InformationalVersion=$version+words-preview"
}
& $dotnet publish $project -c Release @flags -p:DebugType=None -p:EnableCompressionInSingleFile=false -o $output
if ($LASTEXITCODE) { throw 'Publish failed' }
Get-Item (Join-Path $output 'LumaLyrics.exe') | Select-Object FullName,Length
