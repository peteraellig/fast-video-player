# Enters a new setup in player-version.json of the website (read by Updater.cs). Called by build.cmd.
# Order when publishing: first the setup on GitHub (release v<version>, same file name), then this file at fastvideo.ch.
# Do not build the same version again after that: the checksum would no longer match.
# FastVideo Tally and the SRT programs have their own files (tally-version.json, srt-version.json).
param([string]$Site = 'Z:\HTML\Fastvideo')
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$version = (Get-Item (Join-Path $PSScriptRoot 'app\fastvideo-media-player.exe')).VersionInfo.FileVersion
$setup = Join-Path $root "publish\FastVideoMediaPlayer-Setup-$version.exe"
$base = 'https://github.com/peteraellig/fast-video-player/releases'
$entry = [ordered]@{
    version = $version
    url     = "$base/download/v$version/$(Split-Path $setup -Leaf)"
    sha256  = (Get-FileHash $setup -Algorithm SHA256).Hash.ToLower()
    size    = (Get-Item $setup).Length
    notes   = "$base/tag/v$version"
}
$text = ([ordered]@{ format = 1; programs = [ordered]@{ player = [ordered]@{ windows = $entry } } } | ConvertTo-Json -Depth 6).Replace("`r`n", "`n") + "`n"
$utf8 = New-Object Text.UTF8Encoding $false
[IO.File]::WriteAllText((Join-Path $root 'publish\player-version.json'), $text, $utf8) # next to the setup
if (Test-Path $Site) { [IO.File]::WriteAllText((Join-Path $Site 'player-version.json'), $text, $utf8) }
else { Write-Warning "$Site not found: player-version.json is only in publish\" }
Write-Host "player-version.json: $version"
