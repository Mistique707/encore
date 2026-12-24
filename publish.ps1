# Builds the portable folder and zip into .\dist
# Needs: .NET 8 SDK, vendor\ffmpeg (ffmpeg.exe + its DLLs) and vendor\voice (vosk-model-small-en-us-0.15)
param([switch]$NoZip)
$ErrorActionPreference = 'Stop'; $root = $PSScriptRoot; $out = "$root\dist\Encore"
$dotnet = @("$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe", 'dotnet') | Where-Object { Get-Command $_ -ErrorAction SilentlyContinue } | Select-Object -First 1
if (Test-Path $out) { Get-ChildItem $out -Exclude data | Remove-Item -Recurse -Force }
& $dotnet publish "$root\src\Encore.csproj" -c Release -o $out --nologo -v q -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=false -p:PublishReadyToRun=true
if ($LASTEXITCODE) { throw 'build failed' }
New-Item -ItemType Directory -Force "$out\engine" | Out-Null
Copy-Item "$root\vendor\ffmpeg\*" "$out\engine"; Copy-Item "$root\native\encore_timer.dll" "$out\engine"
Copy-Item "$root\vendor\voice" "$out\voice" -Recurse -Force
Copy-Item "$root\README.txt", "$root\LICENSES.txt" $out
if (-not $NoZip) {
  $zip = "$root\dist\Encore-portable.zip"; if (Test-Path $zip) { Remove-Item $zip }
  Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
  $z = [IO.Compression.ZipFile]::Open($zip, 'Create')
  # Never ship your own settings, log or thumbnails.
  Get-ChildItem $out -Recurse -File | Where-Object { $_.FullName -notlike "$out\data\*" } | ForEach-Object {
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z, $_.FullName, ('Encore/' + $_.FullName.Substring($out.Length + 1).Replace('\', '/')), 'Optimal') }
  $z.Dispose(); '{0:N0} MB  {1}' -f ((Get-Item $zip).Length / 1MB), $zip
}
