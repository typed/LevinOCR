param([switch]$Test, [string[]]$DialogueImage)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$kits = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10\UnionMetadata'
$winmd = Get-ChildItem "$kits\10.*\Windows.winmd" | Sort-Object { [version]$_.Directory.Name } | Select-Object -Last 1
$sdk = (dotnet --list-sdks | Where-Object { $_ -match '^[0-9]+\.[0-9]+\.' } | Select-Object -Last 1)
if (!$winmd -or $sdk -notmatch '^(\S+) \[(.+)\]') { throw 'Install a .NET SDK and Windows 10/11 SDK.' }
$compiler = Join-Path $Matches[2] "$($Matches[1])\Roslyn\bincore\csc.dll"
$refs = 'mscorlib','System','System.Core','System.Net.Http','System.Drawing','System.Xaml',
        'System.Windows.Forms','System.Xml','System.Runtime','System.Runtime.WindowsRuntime',
        'System.Runtime.InteropServices.WindowsRuntime','System.Web.Extensions',
        'WPF\WindowsBase','WPF\PresentationCore','WPF\PresentationFramework' |
        ForEach-Object { "/r:$fw\$_.dll" }
$refs += "/r:$($winmd.FullName)"
$assets = Get-ChildItem src\*.xaml | ForEach-Object { "/resource:$($_.FullName),$($_.Name)" }
$files = Get-ChildItem src\*.cs | ForEach-Object FullName
$options = '/noconfig','/nostdlib','/nologo','/optimize+','/langversion:10','/codepage:65001',
           '/platform:x64','/win32manifest:src\app.manifest','/win32icon:src\LevinOCR.ico'
if ($Test) {
    New-Item -ItemType Directory -Path build -Force | Out-Null
    dotnet $compiler $options $refs $assets /target:exe /main:LevinOCR.Tests /out:build\Tests.exe $files tests\Tests.cs
    if ($LASTEXITCODE -ne 0) { throw 'Tests did not compile.' }
    if ($DialogueImage) {
        $fixtures = @((Resolve-Path -LiteralPath $DialogueImage).Path)
        & .\build\Tests.exe @fixtures
    } else {
        & .\build\Tests.exe
    }
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
} else {
    dotnet $compiler $options $refs $assets /target:winexe /out:LevinOCR.exe $files
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    Get-Item .\LevinOCR.exe | Select-Object FullName,Length
}
