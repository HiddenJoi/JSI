param([switch]$Test)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $compiler = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if (!(Test-Path $compiler)) { $compiler = "$env:WINDIR\Microsoft.NET\Framework\v4.0.30319\csc.exe" }
    $options = @('/nologo','/codepage:65001','/optimize+',
        '/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.Net.Http.dll',
        '/r:System.Web.Extensions.dll')
    $files = @('Api.cs','Settings.cs','Tray.cs','Output.cs')
    & $compiler @options /target:winexe /out:JSI.exe @files
    if ($LASTEXITCODE) {throw 'Build failed'}
    if ($Test) {
        $testExe = Join-Path $env:TEMP "JSITest-$PID.exe"
        & $compiler @options /target:exe /main:Checks "/out:$testExe" @files Checks.cs
        if ($LASTEXITCODE) {throw 'Test build failed'}
        & $testExe
        if ($LASTEXITCODE) {throw 'Tests failed'}
    }
} finally { Pop-Location }
