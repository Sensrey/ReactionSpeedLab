$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $scriptDir
try {
    & $csc /nologo /platform:x64 /optimize+ /target:winexe `
        /out:ReactionSpeedLab.exe `
        /r:System.dll `
        /r:System.Drawing.dll `
        /r:System.Windows.Forms.dll `
        NativeMethods.cs DxgiPresenter.cs RawInputParser.cs RawInputThread.cs ReactionEngine.cs StimulusPanel.cs MainForm.cs Program.cs

    if ($LASTEXITCODE -ne 0) {
        throw "Compilation failed with exit code $LASTEXITCODE"
    }
    Write-Host "Build succeeded: $scriptDir\ReactionSpeedLab.exe"
}
finally {
    Pop-Location
}
