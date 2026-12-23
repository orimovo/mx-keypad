# Run in PowerShell 7 on a Windows runner with the .NET SDK and net48 targeting pack.
$ErrorActionPreference = 'Stop'
Push-Location "$PSScriptRoot/.."
try {
    $sdkVersion = dotnet --version
    $sdk = dotnet --list-sdks | Where-Object { $_.StartsWith("$sdkVersion [") }
    if ($sdk -notmatch '\[(.+)\]$') { throw 'Cannot locate active .NET SDK' }
    $compiler = Join-Path $Matches[1] "$sdkVersion/Roslyn/bincore/csc.dll"
    $pack = "${env:ProgramFiles(x86)}\Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8"
    $refs = 'mscorlib', 'System', 'System.Core', 'WindowsBase', 'UIAutomationClient', 'UIAutomationTypes' |
        ForEach-Object { "-r:$pack\$_.dll" }

    foreach ($helper in 'windows/Focus/Focus', 'ai/win/KeyAction', 'ai/win/TerminalFocus') {
        dotnet $compiler -nologo -nostdlib -deterministic -target:exe -optimize+ "-out:$helper.exe" @refs "$helper.cs"
        if ($LASTEXITCODE) { throw "Could not build $helper" }
    }

    dotnet publish windows/Spotify/SpotifyControl.csproj -c Release -o windows/Spotify/publish
    if ($LASTEXITCODE) { throw 'Could not build SpotifyControl' }
    Copy-Item windows/Spotify/NOTICE.txt windows/Spotify/publish/
} finally {
    Pop-Location
}
