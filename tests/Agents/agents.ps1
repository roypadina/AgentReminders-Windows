#Requires -Version 7.2
param([switch]$OutsideCi)

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)

# Every tool launched by this script goes through this check, including when the functions are run on their own.
function Assert-TestHome {
    if (!$IsWindows) { throw 'REFUSED: this check runs only on Windows.' }
    if ($env:CI -ne 'true' -and !$OutsideCi) { throw 'REFUSED: use CI or pass -OutsideCi on a test PC.' }
    $message = 'REFUSED: AGENT_REMINDERS_HOME must be an existing made-up folder below the system temp folder, without links or junctions.'
    if (!$env:AGENT_REMINDERS_HOME -or ![IO.Path]::IsPathFullyQualified($env:AGENT_REMINDERS_HOME)) { throw $message }
    $madeUp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($env:AGENT_REMINDERS_HOME))
    $temp = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath())) + [IO.Path]::DirectorySeparatorChar
    if (!$madeUp.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase) -or ![IO.Directory]::Exists($madeUp)) { throw $message }
    for ($dir = [IO.DirectoryInfo]::new($madeUp); $dir; $dir = $dir.Parent) {
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw $message }
    }
    foreach ($child in 'home', 'data') {
        if (Get-Item -LiteralPath (Join-Path $madeUp $child) -Force -ErrorAction SilentlyContinue) { throw $message }
    }
    $madeUp
}

function Assert-LiveHome([string]$LiveHome) {
    $root = Assert-TestHome
    if ((Split-Path $scratch) -cne $root -or (Split-Path $LiveHome) -cne $scratch -or
        (Split-Path $LiveHome -Leaf) -cnotmatch '^shell-[1-4]$') {
        throw 'REFUSED: the live home must be in this test run.'
    }
    foreach ($path in $scratch, $LiveHome, (Join-Path $LiveHome 'home'), (Join-Path $LiveHome 'data'),
             (Join-Path $LiveHome 'claude'), (Join-Path $LiveHome 'codex'),
             (Join-Path $LiveHome 'appdata'), (Join-Path $LiveHome 'localappdata')) {
        $item = Get-Item -LiteralPath $path -Force
        if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'REFUSED: the live home must contain only folders without links or junctions.'
        }
    }
}

function Start-Checked([string]$Exe, [string[]]$Arguments, [string]$LiveHome, [hashtable]$Variables) {
    $null = Assert-TestHome
    $start = [Diagnostics.ProcessStartInfo]::new($Exe)
    $start.WorkingDirectory = $scratch
    if ($LiveHome) {
        Assert-LiveHome $LiveHome
        foreach ($key in @($start.Environment.Keys)) {
            if ($key -match '^(ANTHROPIC_|CLAUDE|CODEX_|OPENAI_|NPM_CONFIG_|SESSIONHOPPER_)' -or
                $key -in 'AGENT_REMINDERS_STORE', 'NODE_AUTH_TOKEN', 'BASH_ENV', 'ENV', 'PWD') {
                [void]$start.Environment.Remove($key)
            }
        }
        $start.WorkingDirectory = $LiveHome
        $start.Environment['AGENT_REMINDERS_HOME'] = Join-Path $LiveHome 'data'
        $start.Environment['HOME'] = $start.Environment['USERPROFILE'] = Join-Path $LiveHome 'home'
        $start.Environment['APPDATA'] = Join-Path $LiveHome 'appdata'
        $start.Environment['LOCALAPPDATA'] = Join-Path $LiveHome 'localappdata'
        $start.Environment['DOTNET_CLI_HOME'] = Join-Path $LiveHome 'home'
        $start.Environment['CLAUDE_CONFIG_DIR'] = Join-Path $LiveHome 'claude'
        $start.Environment['CODEX_HOME'] = Join-Path $LiveHome 'codex'
        $start.Environment['NPM_CONFIG_USERCONFIG'] = Join-Path $LiveHome 'empty npm config'
        $start.Environment['NPM_CONFIG_GLOBALCONFIG'] = Join-Path $LiveHome 'empty global npm config'
        $start.Environment['NPM_CONFIG_CACHE'] = Join-Path $LiveHome 'npm cache'
        $start.Environment['PATH'] = $testPath
        $start.Environment['CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC'] = '1'
        $start.Environment['ANTHROPIC_BASE_URL'] = 'http://127.0.0.1:1'
    }
    foreach ($name in $Variables.Keys) { $start.Environment[$name] = $Variables[$name] }
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $start.RedirectStandardError = $start.RedirectStandardInput = $true
    $start.StandardOutputEncoding = $start.StandardErrorEncoding = $utf8
    foreach ($arg in $Arguments) { $start.ArgumentList.Add($arg) }
    [Diagnostics.Process]::Start($start)
}

function Invoke-Checked([string]$Exe, [string[]]$Arguments, [int]$ExitCode = 0, [string]$LiveHome,
                        [string]$InputLine, [hashtable]$Variables, [int]$TimeoutMs = 480000) {
    $process = Start-Checked $Exe $Arguments $LiveHome $Variables
    $deadline = [Threading.CancellationTokenSource]::new($TimeoutMs)
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        if ($InputLine) { [void]$process.StandardInput.WriteLineAsync($InputLine).WaitAsync($deadline.Token).GetAwaiter().GetResult() }
        $process.StandardInput.Close()
        $finished = $process.WaitForExitAsync()
        [void][Threading.Tasks.Task]::WhenAll([Threading.Tasks.Task[]]@($finished, $out, $err)).WaitAsync($deadline.Token).GetAwaiter().GetResult()
        $answer = @{ Out = $out.GetAwaiter().GetResult(); Err = $err.GetAwaiter().GetResult() }
        if ($process.ExitCode -ne $ExitCode) {
            throw "$Exe returned $($process.ExitCode), expected ${ExitCode}.`n$($answer.Out)`n$($answer.Err)"
        }
        $answer
    } catch [OperationCanceledException] {
        try { if (!$process.HasExited) { $process.Kill($true) } }
        catch [InvalidOperationException] { }
        throw 'The test tool timed out.'
    } finally {
        $deadline.Dispose()
        $process.Dispose()
    }
}

function Find-GitBash {
    $git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
    for ($folder = Split-Path $git; $folder; $folder = Split-Path $folder) {
        $bash = Join-Path $folder 'bin\bash.exe'
        if (Test-Path -LiteralPath $bash -PathType Leaf) { return $bash }
    }
    throw 'Git Bash was not found.'
}

function Invoke-Shell([string]$Shell, [string]$Command, [int]$ExitCode = 0, [string]$LiveHome) {
    switch ($Shell) {
        'cmd' {
            Assert-LiveHome $LiveHome
            $batch = Join-Path $LiveHome 'agent-command.cmd'
            [IO.File]::WriteAllText($batch, "@echo off`r`nchcp 65001 >nul`r`n$Command`r`nexit /b %errorlevel%`r`n", [Text.Encoding]::ASCII)
            Invoke-Checked $cmd @('/d', '/c', 'agent-command.cmd') $ExitCode $LiveHome
        }
        'Git Bash' { Invoke-Checked $bash @('--noprofile', '--norc', '-c', $Command) $ExitCode $LiveHome }
        default {
            $body = "[Console]::OutputEncoding = [Text.UTF8Encoding]::new(); $Command; exit `$LASTEXITCODE"
            $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($body))
            Invoke-Checked $shells[$Shell] @('-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded) $ExitCode $LiveHome
        }
    }
}

function Read-Json([hashtable]$Answer) {
    if ($Answer.Err -or !$Answer.Out) { throw "Expected JSON on stdout: $($Answer.Err)" }
    ConvertFrom-Json -InputObject $Answer.Out -NoEnumerate
}

function Make-Due([string]$LiveHome, [switch]$Snoozed) {
    # Both due-only commands need a due reminder. Age the one fixture on disk;
    # waiting for wall time or changing the machine's clock is unnecessary.
    Assert-LiveHome $LiveHome
    $path = Join-Path $LiveHome 'data\reminders.json'
    if ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'REFUSED: the reminder fixture must not be a link.'
    }
    $json = [IO.File]::ReadAllText($path)
    $key = if ($Snoozed) { 'snoozedUntil' } else { 'dueAt' }
    $date = [regex]::new('("' + $key + '"\s*:\s*")[^"]+')
    if ($date.Matches($json).Count -ne 1) { throw "Expected just one fixture date named $key." }
    [IO.File]::WriteAllText($path, $date.Replace($json, '${1}2000-01-01T00:00:00Z'), $utf8)
}

function Test-Shell([string]$Shell, [string]$LiveHome) {
    $version = Invoke-Shell $Shell 'agent-reminders.exe --version' 0 $LiveHome
    if ($version.Out -notmatch '^(agent-reminders )?\d+\.\d+\.\d+' -or $version.Err) { throw "$Shell returned the wrong version." }
    $help = Invoke-Shell $Shell 'agent-reminders.exe --help' 0 $LiveHome
    if ($help.Out -notmatch '(?m)^Usage: agent-reminders' -or $help.Err) { throw "$Shell returned the wrong help." }
    $usage = Invoke-Shell $Shell 'agent-reminders.exe unknown-verb --json' 2 $LiveHome
    if ($usage.Out -or $usage.Err -notmatch 'unknown command') { throw "$Shell returned the wrong usage error." }

    $prompt = "Check `"the sample`".`r`nשלום`nWrite one line back."
    [IO.File]::WriteAllText((Join-Path $LiveHome 'example prompt.txt'), $prompt, $utf8)
    $added = Read-Json (Invoke-Shell $Shell 'agent-reminders.exe add --title "Sample check" --in 2d --new-session --prompt-file "example prompt.txt" --json' 0 $LiveHome)
    $id = $added.id
    if ($id -cnotmatch '^[a-f0-9]{8}$' -or $added.title -cne 'Sample check') { throw "$Shell did not add the reminder." }
    $list = Read-Json (Invoke-Shell $Shell 'agent-reminders.exe list --json' 0 $LiveHome)
    if ($list.Count -ne 1 -or $list[0].id -cne $id) { throw "$Shell did not list the reminder." }
    $show = Read-Json (Invoke-Shell $Shell "agent-reminders.exe show $id --json" 0 $LiveHome)
    if ($show.prompt -cne $prompt) { throw "$Shell changed the prompt's quotes, Hebrew or line endings." }
    $edit = Read-Json (Invoke-Shell $Shell "agent-reminders.exe edit $id --title `"Edited sample`" --json" 0 $LiveHome)
    if ($edit.id -cne $id -or $edit.title -cne 'Edited sample') { throw "$Shell did not edit the reminder." }

    $early = Invoke-Shell $Shell "agent-reminders.exe snooze $id --in 1h --json" 1 $LiveHome
    if ($early.Out -or !$early.Err) { throw "$Shell did not report the snooze refusal." }
    Make-Due $LiveHome
    $snoozed = Read-Json (Invoke-Shell $Shell "agent-reminders.exe snooze $id --in 1h --json" 0 $LiveHome)
    if ($snoozed.state -cne 'snoozed' -or !$snoozed.snoozed_until) { throw "$Shell did not snooze the due reminder." }
    Make-Due $LiveHome -Snoozed
    $seen = Read-Json (Invoke-Shell $Shell "agent-reminders.exe seen $id --note `"Sample received`" --json" 0 $LiveHome)
    if (!$seen.seen_at -or $seen.agent_note -cne 'Sample received') { throw "$Shell did not mark the reminder seen." }
    $done = Read-Json (Invoke-Shell $Shell "agent-reminders.exe done $id --json" 0 $LiveHome)
    if ($done.state -cne 'done') { throw "$Shell did not close the reminder as done." }
    $removed = Read-Json (Invoke-Shell $Shell "agent-reminders.exe rm $id --json" 0 $LiveHome)
    if ($removed.id -cne $id) { throw "$Shell did not remove the reminder." }

    $other = Read-Json (Invoke-Shell $Shell 'agent-reminders.exe add --title "Another sample" --in 2d --json' 0 $LiveHome)
    if ($other.id -cnotmatch '^[a-f0-9]{8}$') { throw "$Shell did not return an ID for the second reminder." }
    $dismissed = Read-Json (Invoke-Shell $Shell "agent-reminders.exe dismiss $($other.id) --json" 0 $LiveHome)
    if ($dismissed.state -cne 'dismissed') { throw "$Shell did not dismiss the reminder." }
    $list = Read-Json (Invoke-Shell $Shell 'agent-reminders.exe list --state all --json' 0 $LiveHome)
    if ($list.Count -ne 1 -or $list[0].id -cne $other.id) { throw "$Shell still lists the removed reminder." }

    $null = Invoke-Shell $Shell 'agent-reminders.exe setup install --claude' 0 $LiveHome
    $null = Invoke-Shell $Shell 'agent-reminders.exe setup install --codex' 0 $LiveHome
    $status = Read-Json (Invoke-Shell $Shell 'agent-reminders.exe setup status --json' 0 $LiveHome)
    if (!$status.claude_skill -or !$status.codex_note -or !$status.cli_on_path -or
        $status.cli_path -ine (Join-Path $bin 'agent-reminders.exe')) { throw "$Shell did not install both instructions using the bundled command." }
    Write-Output "ok: $Shell, prompt round trip, reminder actions, exit codes 0/1/2 and setup"
}

function Test-OutputDeadline([string]$LiveHome) {
    # The parent exits immediately. Its child keeps the inherited output pipes open.
    $parent = @'
$start = [Diagnostics.ProcessStartInfo]::new((Join-Path $PSHOME 'pwsh.exe'))
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.WorkingDirectory = $env:SystemRoot
foreach ($arg in '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 10') { $start.ArgumentList.Add($arg) }
[Diagnostics.Process]::Start($start).Dispose()
[IO.File]::WriteAllText((Join-Path $PWD 'output-parent-returned'), '')
'@
    try {
        $null = Invoke-Checked $shells['PowerShell 7'] @('-NoProfile', '-NonInteractive', '-Command', $parent) 0 $LiveHome -TimeoutMs 3000
    } catch {
        if ($_.Exception.Message -ne 'The test tool timed out.') { throw }
        if (!(Test-Path -LiteralPath (Join-Path $LiveHome 'output-parent-returned'))) { throw 'The output probe parent did not finish before the deadline.' }
        Write-Output 'ok: inherited output pipes respect the deadline'
        return
    }
    throw 'Expected the inherited output pipes to time out after the parent exited.'
}

function Test-AgentDiscovery([string]$LiveHome) {
    # A private npm prefix with the same shim layout as a user's global install.
    $null = Invoke-Shell 'cmd' 'call npm.cmd install --global --prefix npm --no-audit --no-fund @anthropic-ai/claude-code@2.1.358 @openai/codex@0.180.0' 0 $LiveHome
    $prefix = Join-Path $LiveHome 'npm'
    $claude = Join-Path $prefix 'node_modules\@anthropic-ai\claude-code\bin\claude.exe'
    $codex = Join-Path $prefix 'node_modules\@openai\codex\bin\codex.js'
    $claudeVersion = (Invoke-Checked $claude @('--version') 0 $LiveHome).Out
    $codexVersion = (Invoke-Checked $node @($codex, '--version') 0 $LiveHome).Out
    if ($claudeVersion -notmatch '^2\.1\.358\b' -or $codexVersion -notmatch '\b0\.180\.0\b') {
        throw 'Unexpected npm agent versions.'
    }

    # The same executables and resume arguments must be selected through the app's launch planner.
    $project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\Core\Core.Tests.csproj'))
    $null = Invoke-Checked $dotnet @('run', '--project', $project, '--', '--filter-method',
        '*.PinnedNpmAgentLookupMatchesTheLaunchPlan', '--zero-tests-policy', 'strict') 0 $LiveHome -Variables @{
        AGENT_REMINDERS_PINNED_NPM = $prefix
        AGENT_REMINDERS_PINNED_NODE = $node
        # No build helper may outlive this call: it would hold files in the made-up home.
        MSBUILDDISABLENODEREUSE = '1'
        UseSharedCompilation = 'false'
    }
    Write-Output 'ok: app launch planner finds the pinned agents and uses the expected arguments'

    # Initialize the CLI to list local slash commands. Never send a user turn.
    $request = '{"type":"control_request","request_id":"skills","request":{"subtype":"initialize"}}'
    $args = @('--print', '--input-format', 'stream-json', '--output-format', 'stream-json', '--verbose',
        '--setting-sources', 'user', '--no-session-persistence')
    $result = Invoke-Checked $claude $args 0 $LiveHome $request
    $reply = $result.Out -split '\r?\n' | Where-Object { $_ } | ForEach-Object { ConvertFrom-Json $_ } |
        Where-Object { $_.type -ceq 'control_response' -and $_.response.request_id -ceq 'skills' }
    if ($reply.response.subtype -cne 'success' -or 'agent-reminders' -cnotin ($reply.response.response.commands.name -replace '^/')) {
        throw 'Claude Code did not discover the installed skill.'
    }

    # Render local inputs with no model turn. A loopback provider also keeps the probe off the network.
    $rendered = Invoke-Checked $node @($codex, '-C', $LiveHome,
        '-c', 'model_provider="fixture"', '-c', 'model_providers.fixture.name="Fixture"',
        '-c', 'model_providers.fixture.base_url="http://127.0.0.1:1/v1"',
        '-c', 'model_providers.fixture.wire_api="responses"', 'debug', 'prompt-input', 'Inspect the sample.') 0 $LiveHome
    if ($rendered.Out -cnotmatch '<!-- agent-reminders:start -->' -or
        $rendered.Out -cnotmatch 'agent-reminders setup guide' -or
        $rendered.Out -cnotmatch '<!-- agent-reminders:end -->') {
        throw 'Codex did not load the installed AGENTS.md note.'
    }
    Write-Output 'ok: npm Claude Code sees the skill and npm Codex sees the note'
}

$fixture = Assert-TestHome
$scratch = Join-Path $fixture "shell checks $([Guid]::NewGuid().ToString('N').Substring(0, 8))"
$published = Join-Path $scratch 'published app'
$null = [IO.Directory]::CreateDirectory($scratch)
try {
    $shells = @{
        'Windows PowerShell' = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        'PowerShell 7' = Join-Path $PSHOME 'pwsh.exe'
    }
    $cmd = Join-Path $env:SystemRoot 'System32\cmd.exe'
    $bash = Find-GitBash
    $dotnet = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
    $node = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source
    $npm = (Get-Command npm.cmd -CommandType Application | Select-Object -First 1).Source
    $publish = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\publish.ps1'))
    $null = Invoke-Checked $shells['PowerShell 7'] @('-NoProfile', '-NonInteractive', '-File', $publish, '-Out', $published)
    $bin = Join-Path $published 'bin'
    $files = @(Get-ChildItem -LiteralPath $bin -Force)
    if ($files.Count -ne 1 -or $files[0].PSIsContainer -or $files[0].Name -cne 'agent-reminders.exe') {
        throw 'Expected one bundled command.'
    }
    Write-Output "Published agent-reminders.exe ($($files[0].Length) bytes)"
    $testPath = @($bin, (Split-Path $node), (Split-Path $npm), (Split-Path $cmd), $env:SystemRoot) -join ';'

    $index = 0
    foreach ($shell in 'Windows PowerShell', 'PowerShell 7', 'cmd', 'Git Bash') {
        $index++
        $live = Join-Path $scratch "shell-$index"
        foreach ($folder in 'home', 'data', 'claude', 'codex', 'appdata', 'localappdata') {
            $null = [IO.Directory]::CreateDirectory((Join-Path $live $folder))
        }
        Test-Shell $shell $live
    }
    Test-OutputDeadline $live
    Test-AgentDiscovery $live
} finally {
    Remove-Item -LiteralPath $scratch -Force -Recurse
}
