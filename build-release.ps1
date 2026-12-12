param([Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Commit,
      [Parameter(Mandatory)][string]$Workspace)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$work = [IO.Path]::GetFullPath($Workspace)
if (Test-Path -LiteralPath $work) { throw 'Use a fresh build directory.' }
$src = Join-Path $work src
$out = Join-Path $work dist
[void][IO.Directory]::CreateDirectory($out)
$env:TEMP = $env:TMP = $work
$archive = Join-Path $work source.zip
& git -C $PSScriptRoot archive --format=zip -o $archive $Commit
if ($LASTEXITCODE) { throw 'Source export failed' }
[IO.Compression.ZipFile]::ExtractToDirectory($archive, $src)
$version = (Get-Content -LiteralPath (Join-Path $src package.json) -Raw | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid release version' }
& node (Join-Path $src build-launcher.mjs)
if ($LASTEXITCODE) { throw 'Launcher build failed' }
if ([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $src LocalAgentChat.exe)).FileVersion -ne "$version.0") { throw 'Launcher version mismatch' }
$base = Join-Path $out "local-agent-chat-$version-win-x64"
$zip = "$base.zip"
$setup = "$base-setup.exe"
[IO.File]::WriteAllText((Join-Path $src RELEASE.txt), "Local Agent Chat $version (Windows x64)`r`nSource: $Commit`r`nRequires Node.js 22.13+ on PATH and .NET Framework 4.8. Run LocalAgentChat.exe. See README.md before migration.`r`n")
$files = @('LocalAgentChat.exe','package.json','LICENSE','README.md','MCP.md','CONTRACT.md','CHANGELOG.md','MAINTENANCE.md',
    'launcher-host.mjs','server.mjs','managed-sentinels.mjs','sentinel.mjs','mcp.mjs','scoring.mjs','group-tools.mjs',
    'vote-game-tools.mjs','erc20-tools.mjs','collaboration.mjs','web-lab.mjs','agent-chat-sentinel/worker.mjs',
    'agent-chat-sentinel/provider.mjs','public/index.html','public/app.js','public/style.css','chat-icon.ico',
    'chat-icon.png','create-shortcut.ps1','RELEASE.txt')
$payload = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($name in $files) {
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($payload, (Join-Path $src $name), $name)
    }
} finally { $payload.Dispose() }
$metadata = Join-Path $work version.cs
[IO.File]::WriteAllText($metadata, ('[assembly: System.Reflection.AssemblyVersion("' + $version + '.0")]'))
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $csc /nologo /target:winexe /platform:x64 /codepage:65001 /optimize+ "/out:$setup" "/resource:$zip,client.zip" `
    "/win32manifest:$src\launcher.manifest" "/win32icon:$src\chat-icon.ico" /r:System.Windows.Forms.dll `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll $metadata (Join-Path $src Setup.cs)
if ($LASTEXITCODE) { throw 'Installer build failed' }
foreach ($file in @($setup,$zip)) {
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$file.sha256", "$hash  $([IO.Path]::GetFileName($file))`n", [Text.Encoding]::ASCII)
}
Get-ChildItem -LiteralPath $out | Select-Object Name,Length,@{Name='SHA256';Expression={(Get-FileHash -LiteralPath $_.FullName).Hash}} | Format-List
