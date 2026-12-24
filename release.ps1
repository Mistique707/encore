# Publishes a new version. Every installed copy (1.1.0 or newer) then offers it as a one-click update.
#   1. Raise <Version> in src\Encore.csproj.
#   2. Write what changed in src\whatsnew.txt, one line each. Encore shows these lines, and so does the release page.
#   3. Commit, then run this script. Needs the GitHub CLI (gh), signed in.
$ErrorActionPreference = 'Stop'; Set-Location $PSScriptRoot
$v = ([xml](Get-Content src\Encore.csproj -Raw)).Project.PropertyGroup.Version; $git = '-c', 'credential.helper=', '-c', 'credential.helper=!gh auth git-credential'
if (git status --porcelain) { throw 'Commit your changes first.' }
if (git @git ls-remote --tags origin "v$v") { throw "Version $v is already released. Raise <Version> in src\Encore.csproj." }
& .\publish.ps1

$notes = (Get-Content src\whatsnew.txt -Encoding UTF8 | Where-Object { $_.Trim() } | ForEach-Object { "- $_" }) -join "`n"
$notes += "`n`n**Have 1.1.0 or newer?** Encore offers this update by itself: click **Update** in its window.`n`n" +
  "**New here, or still on 1.0.0?** Download ``Encore-portable.zip``. If Encore is running, quit it from the tray first. Right-click the zip, choose **Extract All**, and run ``Encore.exe``. Any folder of yours will do, such as Documents. In Program Files, Encore cannot update itself. " +
  "To keep your settings from 1.0.0, copy the ``data`` folder from the old Encore folder into the new one.`n`n" +
  "Windows may show `"Windows protected your PC`", because the app is not signed. Click **More info**, then **Run anyway**."
[IO.File]::WriteAllText("$PSScriptRoot\dist\notes.md", $notes)
git @git push origin HEAD:main; if ($LASTEXITCODE) { throw 'push failed' }
# gh uploads both files before the release becomes visible, so nobody ever sees half of it.
gh release create "v$v" dist\Encore-portable.zip dist\update.json --title "Encore $v" --notes-file dist\notes.md --target (git rev-parse HEAD); if ($LASTEXITCODE) { throw 'release failed' }
git @git fetch --tags origin
