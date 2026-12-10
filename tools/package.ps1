# Builds the zip that goes on a GitHub release: one self-contained ClipDeck.exe (it carries
# its own .NET runtime, so testers install nothing but ffmpeg), the font licence, the
# project licence and a short read-me.
#
#   powershell -ExecutionPolicy Bypass -File tools\package.ps1
#
# Output: dist\ClipDeck-<version>-win-x64.zip
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$proj = Join-Path $root "src\ClipDeck\ClipDeck.csproj"
$version = (([xml](Get-Content $proj)).Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
$dist = Join-Path $root "dist"
$stage = Join-Path $dist "ClipDeck"
$zip = Join-Path $dist "ClipDeck-$version-win-x64.zip"

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# WPF can't be trimmed; its native pieces are bundled and unpacked on first run.
dotnet publish $proj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:GenerateDocumentationFile=false `
    -o $stage --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

Copy-Item (Join-Path $root "LICENSE") $stage
@"
clipdeck $version  (beta)

1. install ffmpeg once - open powershell and run:
       winget install Gyan.FFmpeg
2. run ClipDeck.exe. windows may say "windows protected your pc":
   click "more info", then "run anyway" (the app isn't code-signed).
3. pick your microphone in the settings window, then close it.
   clipdeck keeps running in the tray (the white dot).

ctrl + alt + s    save the last 30 seconds
ctrl + alt + r    start / stop a recording
ctrl + alt + b    arm / disarm

clips go to Videos\ClipDeck. keep this folder somewhere permanent
(not Downloads) if you tick "start when i sign in".

problems: right-click the tray dot -> view log, and send that file.
"@ | Set-Content (Join-Path $stage "READ ME.txt") -Encoding utf8

if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip
$mb = (Get-Item $zip).Length / 1MB
"wrote $zip ({0:N1} MB)" -f $mb
Get-ChildItem $stage -Recurse -File | ForEach-Object { "  {0,-28} {1,8:N1} MB" -f $_.FullName.Substring($stage.Length + 1), ($_.Length / 1MB) }
