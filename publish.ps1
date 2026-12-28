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
Copy-Item "$root\vendor\ffmpeg\*" "$out\engine"
Copy-Item "$root\vendor\voice" "$out\voice" -Recurse -Force
# The speech model comes with statistics about whole English sentences. Encore only listens for set phrases, which it describes itself, so all it
# needs from that file is the list of words. This saves 20 MB on disk and 40 MB of RAM. The format is OpenFst's: a header, two equal word lists, the graph.
Add-Type -TypeDefinition @'
using System; using System.IO; using System.Text;
public static class SpeechGraph
{
    const int Magic = 2125659606;
    public static byte[] WordsOnly(byte[] all)
    {
        var r = new BinaryReader(new MemoryStream(all)); Action skip = () => r.ReadBytes(r.ReadInt32()); int from = 0, to = 0;
        if (r.ReadInt32() != Magic) throw new InvalidDataException("unknown speech model"); skip(); skip(); r.ReadInt32(); int lists = r.ReadInt32(); r.ReadBytes(32);
        for (int k = 1; k <= 2; k++)
        {
            if ((lists & k) == 0) throw new InvalidDataException("no word list in the speech model");
            from = (int)r.BaseStream.Position; r.ReadInt32(); skip(); r.ReadInt64(); for (long n = r.ReadInt64(); n > 0; n--) { skip(); r.ReadInt64(); } to = (int)r.BaseStream.Position;
        }
        var m = new MemoryStream(); var w = new BinaryWriter(m); w.Write(Magic); foreach (var s in new[] { "vector", "standard" }) { w.Write(s.Length); w.Write(Encoding.ASCII.GetBytes(s)); }
        w.Write(2); w.Write(2); w.Write(3L); w.Write(0L); w.Write(1L); w.Write(0L); w.Write(all, from, to - from); w.Write(0f); w.Write(0L); // a graph with one state and nothing in it
        return m.ToArray();
    }
}
'@
$graph = "$out\voice\graph\Gr.fst"; [IO.File]::WriteAllBytes($graph, [SpeechGraph]::WordsOnly([IO.File]::ReadAllBytes($graph)))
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
