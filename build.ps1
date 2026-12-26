$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$refs = @(
    "/r:System.dll",
    "/r:System.Core.dll",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.dll",
    "/r:C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Runtime.WindowsRuntime.dll",
    "/r:C:\Windows\System32\WinMetadata\Windows.Foundation.winmd",
    "/r:C:\Windows\System32\WinMetadata\Windows.Storage.winmd",
    "/r:C:\Windows\System32\WinMetadata\Windows.Data.winmd",
    "/r:C:\Windows\System32\WinMetadata\Windows.Graphics.winmd",
    "/r:C:\Windows\System32\WinMetadata\Windows.UI.winmd"
)

$outExe = Join-Path $PSScriptRoot "PDF_SPLIT_APP.exe"
$sources = @(
    (Join-Path $PSScriptRoot "src\PdfAnnotations.cs"),
    (Join-Path $PSScriptRoot "src\AnnotControls.cs"),
    (Join-Path $PSScriptRoot "src\PdfLosslessSplitter.cs"),
    (Join-Path $PSScriptRoot "src\PdfSecurity.cs"),
    (Join-Path $PSScriptRoot "src\PageGridView.cs"),
    (Join-Path $PSScriptRoot "src\PrintDialogForm.cs"),
    (Join-Path $PSScriptRoot "src\PdfSplitApp.cs")
)

& $csc /nologo /target:winexe /optimize+ /platform:x64 /out:$outExe $refs $sources
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE"
}

$sizeKB = [Math]::Round((Get-Item $outExe).Length / 1024, 2)
Write-Host "Built $outExe ($sizeKB KB)"
