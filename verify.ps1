# verify.ps1 - builds this source and compares it with the files players get from ferns.club.
#
#   powershell -ExecutionPolicy Bypass -File verify.ps1                     the live files
#   powershell -ExecutionPolicy Bypass -File verify.ps1 -File <some.exe>    a launcher or installer you already have
# Nothing that is downloaded is run.
param([string]$File = '')
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'build.ps1') | Out-Host
$out = Join-Path $PSScriptRoot 'out'
$built = @{}
foreach ($n in 'FernsLauncher.exe', 'Ferns_Installer.exe') { $built[$n] = (Get-FileHash (Join-Path $out $n) -Algorithm SHA256).Hash }
if ($File) {
  $h = (Get-FileHash $File -Algorithm SHA256).Hash
  $hit = $built.Keys | Where-Object { $built[$_] -eq $h }
  if ($hit) { "SAME: $File is $hit built from this source"; exit 0 }
  "DIFFERENT: $File is not what this source builds (another version, or changed)"; exit 1
}
[Net.ServicePointManager]::SecurityProtocol = 'Tls12'
$bad = 0
$live = @{ 'FernsLauncher.exe' = 'https://gamejoin.ferns.club/v1/launcher-update/FernsLauncher.exe?v=' + $built['FernsLauncher.exe'].ToLower()
           'Ferns_Installer.exe' = 'https://internalcdn.ferns.club/Ferns_Installer.exe' }
foreach ($n in $live.Keys) {
  $web = New-Object Net.WebClient
  $web.Headers['User-Agent'] = 'FernsLauncher/verify'
  $sha = -join ([Security.Cryptography.SHA256]::Create().ComputeHash($web.DownloadData($live[$n])) | ForEach-Object { $_.ToString('X2') })
  if ($sha -eq $built[$n]) { "SAME: the live $n" } else { "DIFFERENT: the live $n has SHA-256 $($sha.ToLower())"; $bad = 1 }
}
exit $bad
