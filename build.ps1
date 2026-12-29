# build.ps1 - builds FernsLauncher.exe and Ferns_Installer.exe into out\.
#
#   powershell -ExecutionPolicy Bypass -File build.ps1
#
# The same source always gives the same bytes, on any PC and in any folder: the compiler is one exact version of
# Microsoft's C# compiler, fetched from nuget.org and checked against the hash below, and it runs in deterministic mode.
# -Csc <path> uses another csc.exe; the hashes are then likely to differ from the released files.
# ASCII ONLY in this file.
param([string]$OutDir = '', [string]$Csc = '', [switch]$Dev)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $root 'out' }
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

$compiler = '4.14.0'
$compilerSha = '941A9CF3EA618D88D01A3DD6B1A45A06BCF07716A9F81CE4031CAA3EDD24A845'
if (-not $Csc) {
  $tools = Join-Path $root ".tools\$compiler"
  $Csc = Join-Path $tools 'tasks\net472\csc.exe'
  if (-not (Test-Path $Csc)) {
    New-Item -ItemType Directory -Force $tools | Out-Null
    $zip = Join-Path $root ".tools\$compiler.zip"
    [Net.ServicePointManager]::SecurityProtocol = 'Tls12'
    (New-Object Net.WebClient).DownloadFile("https://api.nuget.org/v3-flatcontainer/microsoft.net.compilers.toolset/$compiler/microsoft.net.compilers.toolset.$compiler.nupkg", $zip)
    if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $compilerSha) { throw 'the downloaded compiler does not have the expected hash' }
    Expand-Archive $zip $tools
  }
}

$ver = (Get-Content (Join-Path $root 'launcher\version.txt') -TotalCount 1).Trim()
if ($ver -notmatch '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$') { throw "version.txt: '$ver' is not a.b.c.d" }
$fw = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'

function Build([string]$out, [string]$title, [string]$desc, [string[]]$options, [string[]]$source) {
  $info = Join-Path $OutDir 'AssemblyInfo.g.cs'
  [IO.File]::WriteAllText($info, (@(
    "[assembly: System.Reflection.AssemblyVersion(`"$ver`")]", "[assembly: System.Reflection.AssemblyFileVersion(`"$ver`")]",
    "[assembly: System.Reflection.AssemblyInformationalVersion(`"$ver`")]", "[assembly: System.Reflection.AssemblyTitle(`"$title`")]",
    "[assembly: System.Reflection.AssemblyDescription(`"$desc`")]", '[assembly: System.Reflection.AssemblyCompany("Ferns")]',
    '[assembly: System.Reflection.AssemblyProduct("Ferns Player")]', '[assembly: System.Reflection.AssemblyCopyright("Copyright (C) 2026 Ferns")]') -join "`n") + "`n")
  $refs = 'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.IO.Compression', 'System.IO.Compression.FileSystem' |
    ForEach-Object { "/r:$(Join-Path $fw "$_.dll")" }
  & $Csc /noconfig /nostdlib+ /nologo /deterministic+ /langversion:5 /target:winexe /optimize+ /debug- /nowarn:162,429,1701,1702 $refs $options "/out:$out" $source $info
  if ($LASTEXITCODE -ne 0) { throw "could not compile $out" }
  Remove-Item $info
}

$l = Join-Path $root 'launcher'
$ico = Join-Path $l 'ferns.ico'
$src = 'FernsLauncher.cs', 'GameClient.cs', 'Log.cs', 'Updater.cs', 'ClientUpdate.cs', 'StartView.cs', 'Telemetry.cs', 'GameWindow.cs' | ForEach-Object { Join-Path $l $_ }
$opt = '/platform:x64', "/win32icon:$ico", "/win32manifest:$l\launcher.manifest", "/resource:$l\lips.png,lips.png", "/resource:$ico,ferns.ico"
$launcher = Join-Path $OutDir 'FernsLauncher.exe'
Build $launcher 'Ferns Launcher' 'Ferns Player launcher' ($opt + '/define:PROD') $src
if ($Dev) { Build (Join-Path $OutDir 'FernsLauncherDev.exe') 'Ferns Launcher' 'Ferns Player launcher' ($opt + '/define:DEV') $src }

$i = Join-Path $root 'installer'
$setup = Join-Path $OutDir 'Ferns_Installer.exe'
Build $setup 'Ferns Player Setup' 'Installs Ferns Player' ('/platform:anycpu', "/win32icon:$ico", "/win32manifest:$i\setup.manifest", "/resource:$launcher,FernsLauncher.exe") @(Join-Path $i 'FernsNativeSetup.cs')

foreach ($f in $launcher, $setup) {
  "{0}  {1}`n  MD5     {2}`n  SHA-256 {3}" -f (Split-Path $f -Leaf), $ver, (Get-FileHash $f -Algorithm MD5).Hash.ToLower(), (Get-FileHash $f -Algorithm SHA256).Hash.ToLower()
}
