$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
$version = '1.0.4402.50'
$expected = 'CE932A5FC2E49A050839434EEC3D31F8FF0B7CB8E2FFCC79CB541B256F4B1F2B'
$sdk = '.local\WebView2'
if (-not (Test-Path -LiteralPath "$sdk\lib\net462\Microsoft.Web.WebView2.Core.dll")) {
  New-Item -ItemType Directory -Force -Path '.local' | Out-Null
  $zip = '.local\webview2.zip'
  Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$version/microsoft.web.webview2.$version.nupkg" -OutFile $zip
  if ((Get-FileHash -LiteralPath $zip).Hash -ne $expected) { throw 'WebView2 SDK checksum mismatch' }
  Expand-Archive -LiteralPath $zip -DestinationPath $sdk -Force
}
Copy-Item -LiteralPath "$sdk\LICENSE.txt" -Destination 'desktop\WebView2-LICENSE.txt' -Force
Copy-Item -LiteralPath "$sdk\NOTICE.txt" -Destination 'desktop\WebView2-NOTICE.txt' -Force
$lib = "$sdk\lib\net462"
$core = "$lib\Microsoft.Web.WebView2.Core.dll"
$forms = "$lib\Microsoft.Web.WebView2.WinForms.dll"
$native = "$sdk\runtimes\win-x64\native\WebView2Loader.dll"
Add-Type -AssemblyName System.Drawing
$bitmap = [Drawing.Bitmap]::new(64,64)
$graphic = [Drawing.Graphics]::FromImage($bitmap)
$graphic.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
$box = [Drawing.Drawing2D.GraphicsPath]::new()
$box.AddArc(0,0,28,28,180,90)
$box.AddArc(36,0,28,28,270,90)
$box.AddArc(36,36,28,28,0,90)
$box.AddArc(0,36,28,28,90,90)
$box.CloseFigure()
$graphic.FillPath([Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(36,90,72)), $box)
$pen = [Drawing.Pen]::new([Drawing.Color]::FromArgb(247,250,241),4)
$pen.StartCap = $pen.EndCap = [Drawing.Drawing2D.LineCap]::Round
$graphic.DrawLine($pen,16,21,47,21)
$graphic.DrawLine($pen,16,32,47,32)
$graphic.DrawLine($pen,16,43,35,43)
$icon = [Drawing.Icon]::FromHandle($bitmap.GetHicon())
$stream = [IO.File]::Create((Join-Path (Get-Location).Path '.local\logo.ico'))
try { $icon.Save($stream) } finally { $stream.Close(); $graphic.Dispose(); $bitmap.Dispose(); $icon.Dispose(); $pen.Dispose() }
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$name = ([string][char]0x65E5) + [char]0x5E8F + '.exe'
& $csc /nologo /codepage:65001 /optimize+ /target:winexe /platform:x64 "/out:$name" /win32icon:.local\logo.ico /win32manifest:desktop\app.manifest `
  /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll "/reference:$core" "/reference:$forms" `
  "/resource:$core,Microsoft.Web.WebView2.Core.dll" "/resource:$forms,Microsoft.Web.WebView2.WinForms.dll" "/resource:$native,WebView2Loader.dll" `
  /resource:dist\index.html,index.html /resource:desktop\WebView2-LICENSE.txt,WebView2-LICENSE.txt /resource:desktop\WebView2-NOTICE.txt,WebView2-NOTICE.txt `
  desktop\App.cs desktop\Records.cs desktop\GitSync.cs
if ($LASTEXITCODE -ne 0) { throw 'Windows build failed' }
Get-Item -LiteralPath $name | Select-Object Name,Length
