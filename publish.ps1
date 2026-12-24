# Builds the portable folder, the zip and update.json into .\dist
# Needs: .NET 8 SDK, vendor\ffmpeg (ffmpeg.exe + its DLLs) and vendor\voice (vosk-model-small-en-us-0.15)
# -Version and -Dist are for trying out updates without touching the real version.
param([switch]$NoZip, [string]$Version, [string]$Dist = "$PSScriptRoot\dist")
$ErrorActionPreference = 'Stop'; $root = $PSScriptRoot; $out = "$Dist\Encore"
if (-not $Version) { $Version = ([xml](Get-Content "$root\src\Encore.csproj" -Raw)).Project.PropertyGroup.Version }
$dotnet = @("$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe", 'dotnet') | Where-Object { Get-Command $_ -ErrorAction SilentlyContinue } | Select-Object -First 1
if (Test-Path $out) { Get-ChildItem $out -Exclude data | Remove-Item -Recurse -Force }
& $dotnet publish "$root\src\Encore.csproj" -c Release -o "$out\app" --nologo -v q -p:PublishReadyToRun=true "-p:Version=$Version"
if ($LASTEXITCODE) { throw 'build failed' }

# Encore.exe belongs in the top folder and starts app\Encore.dll. The .NET launcher keeps that path in a fixed field of its own.
$exe = [IO.File]::ReadAllBytes("$out\app\Encore.exe"); $text = [Text.Encoding]::GetEncoding(28591).GetString($exe); $field = "Encore.dll" + "`0" * 16
$at = $text.IndexOf($field, [StringComparison]::Ordinal); if ($at -lt 0 -or $text.IndexOf($field, $at + 1, [StringComparison]::Ordinal) -ge 0) { throw 'launcher not as expected' }
$path = [Text.Encoding]::UTF8.GetBytes('app\Encore.dll'); [Array]::Copy($path, 0, $exe, $at, $path.Length)
[IO.File]::WriteAllBytes("$out\Encore.exe", $exe); Remove-Item "$out\app\Encore.exe"

New-Item -ItemType Directory -Force "$out\engine" | Out-Null
Copy-Item "$root\vendor\ffmpeg\*" "$out\engine"; Copy-Item "$root\native\encore_timer.dll" "$out\engine"
Copy-Item "$root\vendor\voice" "$out\voice" -Recurse -Force
Copy-Item "$root\README.txt", "$root\LICENSES.txt" $out
if ($NoZip) { return }

$zip = "$Dist\Encore-portable.zip"; if (Test-Path $zip) { Remove-Item $zip }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$z = [IO.Compression.ZipFile]::Open($zip, 'Create'); $files = [ordered]@{}
# Never ship your own settings, log or thumbnails.
Get-ChildItem $out -Recurse -File | Where-Object { $_.FullName -notlike "$out\data\*" } | ForEach-Object {
  $name = $_.FullName.Substring($out.Length + 1).Replace('\', '/')
  [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z, $_.FullName, "Encore/$name", 'Optimal')
  $files[$name] = [ordered]@{ size = $_.Length; sha256 = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower() }
}
$z.Dispose()
# What installed copies read to find out what is new and which files they need.
$notes = @([IO.File]::ReadAllLines("$root\src\whatsnew.txt") | Where-Object { $_.Trim() }) # Get-Content would drag file paths into the JSON
$info = [ordered]@{ version = $Version; notes = $notes; zipSize = (Get-Item $zip).Length; files = $files } | ConvertTo-Json -Depth 5 -Compress
[IO.File]::WriteAllText("$Dist\update.json", $info)
'{0}  {1:N0} MB, {2} files  {3}' -f $Version, ((Get-Item $zip).Length / 1MB), $files.Count, $zip
