$ErrorActionPreference = "Stop"

$Root = $PSScriptRoot
$CscCandidates = @(
    "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe",
    "C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe"
)
$Csc = $CscCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $Csc) {
    throw "Could not find .NET Framework 4.0 csc.exe."
}

$OutExe = Join-Path $Root "PrehistoricTribesLauncher.exe"
$IconPath = Join-Path $Root "src\Game\icon.ico"

$Args = @(
    "/nologo",
    "/target:winexe",
    "/optimize+",
    "/out:$OutExe",
    "/r:System.Drawing.dll",
    "/r:System.Windows.Forms.dll",
    "/r:System.IO.Compression.dll",
    "/r:System.IO.Compression.FileSystem.dll"
)
if (Test-Path $IconPath) {
    $Args += "/win32icon:$IconPath"
}
$Args += @(
    (Join-Path $Root "src\Launcher\Launcher.cs"),
    (Join-Path $Root "src\Transpiler\Bytecode.cs"),
    (Join-Path $Root "src\Transpiler\ClassFile.cs"),
    (Join-Path $Root "src\Transpiler\JarTranspiler.cs"),
    (Join-Path $Root "src\Transpiler\GamePatcher.cs")
)

Write-Host "Building PrehistoricTribesLauncher.exe..."
& $Csc @Args
if ($LASTEXITCODE -ne 0) {
    throw "csc.exe failed with exit code $LASTEXITCODE"
}
Write-Host "Built: $OutExe"
