# Builds Downdraft.exe and DowndraftSetup.exe with the C# compiler that ships with Windows. Use -Test to run the engine tests, -Version 1.2.3 to set the version.
param([switch]$Test, [string]$Version)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$versionFile = "Version.cs"
if ($Version) {
    if ($Version -notmatch "^\d{1,4}\.\d{1,4}\.\d{1,4}$") { throw "The version must look like 1.2.3" }
    $versionFile = "Version.g.cs"
    (Get-Content Version.cs -Raw) -replace "AssemblyVersion\(.*?\)", "AssemblyVersion(`"$Version.0`")" | Set-Content $versionFile -Encoding UTF8
}
$net = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$common = '/nologo', '/optimize+', '/highentropyva+', '/platform:x64', '/codepage:65001', '/r:System.Runtime.Serialization.dll', '/r:System.Management.dll'

if ($Test) {
    & "$net\csc.exe" @common /out:Test.exe Test.cs Scanner.cs Download.cs $versionFile
    if ($LASTEXITCODE) { exit 1 }
    .\Test.exe
    exit $LASTEXITCODE
}

# App icon: a white download glyph on a blue rounded tile, stored as a PNG inside an .ico
Add-Type -AssemblyName System.Drawing
$bmp = New-Object Drawing.Bitmap 256, 256
$g = [Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = 'AntiAlias'
$path = New-Object Drawing.Drawing2D.GraphicsPath
foreach ($a in @(8, 8, 180), @(152, 8, 270), @(152, 152, 0), @(8, 152, 90)) { $path.AddArc($a[0], $a[1], 96, 96, $a[2], 90) }
$path.CloseFigure()
$g.FillPath((New-Object Drawing.SolidBrush ([Drawing.Color]::FromArgb(0, 120, 212))), $path)
$pen = New-Object Drawing.Pen ([Drawing.Color]::White), 20
$pen.StartCap = $pen.EndCap = $pen.LineJoin = 'Round'
$g.DrawLine($pen, 128, 60, 128, 150)
$g.DrawLines($pen, [Drawing.Point[]]@('88,112', '128,152', '168,112'))
$g.DrawLine($pen, 80, 194, 176, 194)
$png = New-Object IO.MemoryStream
$bmp.Save($png, [Drawing.Imaging.ImageFormat]::Png)
$w = New-Object IO.BinaryWriter ([IO.File]::Create("$PSScriptRoot\app.ico"))
foreach ($n in 0, 1, 1, 0, 0, 1, 32) { $w.Write([uint16]$n) }
$w.Write([uint32]$png.Length); $w.Write([uint32]22); $w.Write($png.ToArray()); $w.Close()

$ui = '/target:winexe', '/win32icon:app.ico', '/win32manifest:app.manifest', '/resource:MainWindow.xaml', "/lib:$net\WPF",
    '/r:PresentationCore.dll', '/r:PresentationFramework.dll', '/r:WindowsBase.dll', '/r:System.Xaml.dll'
& "$net\csc.exe" @common @ui /out:Downdraft.exe App.cs Browser.cs Theme.cs Shell.cs Scanner.cs Download.cs $versionFile
if ($LASTEXITCODE) { exit 1 }
$extension = Get-ChildItem extension | ForEach-Object { "/resource:extension\$($_.Name),$($_.Name)" }
& "$net\csc.exe" @common @ui $extension /out:DowndraftSetup.exe /resource:Downdraft.exe /resource:Setup.xaml Setup.cs Browser.cs Theme.cs Shell.cs $versionFile
exit $LASTEXITCODE
