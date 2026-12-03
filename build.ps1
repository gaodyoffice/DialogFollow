# build.ps1 —— 重新编译 DialogFollow.exe（.NET Framework 4.8 自带编译器，无第三方依赖）
# 用法：在本目录执行 powershell -ExecutionPolicy Bypass -File build.ps1

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "找不到 csc.exe（需要 .NET Framework 4.x）" }

$gac = "C:\Windows\Microsoft.NET\assembly\GAC_MSIL"
$refs = @(
    "$gac\UIAutomationClient\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationClient.dll",
    "$gac\UIAutomationTypes\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationTypes.dll",
    "$gac\WindowsBase\v4.0_4.0.0.0__31bf3856ad364e35\WindowsBase.dll",
    "System.Windows.Forms.dll",
    "System.Drawing.dll",
    "System.Core.dll"
)
$argsList = @("/nologo", "/target:winexe", "/out:$PSScriptRoot\DialogFollow.exe") +
            ($refs | ForEach-Object { "/r:$_" }) +
            @("$PSScriptRoot\DialogFollow.cs")

& $csc @argsList
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }
"编译完成: $PSScriptRoot\DialogFollow.exe  $((Get-Item "$PSScriptRoot\DialogFollow.exe").Length) B"
