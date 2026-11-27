$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"
$fx  = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"

$outExe = Join-Path $root "ShiftConvert.exe"
$sources = Get-ChildItem (Join-Path $root "src\*.cs") | ForEach-Object { $_.FullName }

& $csc `
    /nologo `
    /target:winexe `
    /optimize+ `
    /platform:x64 `
    /out:"$outExe" `
    /reference:"$wpf\PresentationFramework.dll" `
    /reference:"$wpf\PresentationCore.dll" `
    /reference:"$wpf\WindowsBase.dll" `
    /reference:"$wpf\UIAutomationClient.dll" `
    /reference:"$wpf\UIAutomationTypes.dll" `
    /reference:"$fx\System.Xaml.dll" `
    /reference:"$fx\System.Windows.Forms.dll" `
    /reference:"$fx\System.Drawing.dll" `
    /reference:"$fx\Microsoft.CSharp.dll" `
    /reference:"$fx\System.Web.Extensions.dll" `
    $sources

if ($LASTEXITCODE -ne 0) {
    throw "csc.exe failed with exit code $LASTEXITCODE"
}
Write-Host "Built $outExe successfully!"
