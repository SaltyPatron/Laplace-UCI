# Run against a built or installed product with the real substrate configuration.
# Every completed bestmove must agree with the reported principal variation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Engine,
    [Parameter(Mandatory)][string]$Variant,
    [int]$DeadlineMs = 55000
)
$ErrorActionPreference = 'Stop'
$start = [Diagnostics.ProcessStartInfo]::new((Resolve-Path -LiteralPath $Engine).Path)
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.Environment['LAPLACE_UCI_SUBSTRATE'] = 'substrate'
$child = [Diagnostics.Process]::Start($start)
$elapsed = [Diagnostics.Stopwatch]::StartNew()
function Send-UciCommand([string]$Command) {
    $child.StandardInput.WriteLine($Command)
    $child.StandardInput.Flush()
}
function Read-UciResponse([string]$Pattern) {
    while ($true) {
        $remaining = $DeadlineMs - $elapsed.ElapsedMilliseconds
        if ($remaining -le 0) { throw "Timed out waiting for $Pattern" }
        $line = $child.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromMilliseconds($remaining)).GetAwaiter().GetResult()
        if ($null -eq $line) { throw "Unexpected EOF waiting for $Pattern" }
        if ($line -match 'failed|refused|unavailable|^bestmove (0000|\(none\))|^\{') { throw $line }
        $line
        if ($line -match $Pattern) { return }
    }
}
function Test-UciSearch([string]$Position, [string]$Search) {
    $elapsed.Restart()
    Send-UciCommand $Position
    Send-UciCommand $Search
    $lines = @()
    if ($Search -eq 'go infinite') {
        $lines += Read-UciResponse '^(info depth \d+ .* pv |bestmove )'
        if ($lines[-1] -like 'bestmove *') { throw 'Unsolicited bestmove before stop' }
        Send-UciCommand stop
    }
    $lines += Read-UciResponse '^bestmove '
    $wall = $elapsed.ElapsedMilliseconds
    $pv = @($lines | Where-Object { $_ -match '^info depth \d+ score (cp|mate) -?\d+ .* pv \S+' })
    if (!$pv.Count) { throw "Missing scored variation for $Search" }
    $moves = ($pv[-1] -split ' pv ', 2)[1]
    if (($lines[-1] -split ' ')[1] -cne ($moves -split ' ')[0]) { throw "PV mismatch for $Search" }
    $provider = $lines | Where-Object { $_ -match '^info string providers native=' } | Select-Object -Last 1
    if (!$provider) { throw "Missing native provider for $Search" }
    # Re-submit every ply through the same variant and history. A refused
    # position must surface before the next protocol fence.
    $separator = if ($Position.Contains(' moves ')) { ' ' } else { ' moves ' }
    Send-UciCommand ($Position + $separator + $moves)
    Send-UciCommand uci
    $null = Read-UciResponse '^uciok$'
    [pscustomobject]@{ position=$Position; command=$Search; ms=$wall; pv=$pv[-1]; provider=$provider; best=$lines[-1] }
}
try {
    Send-UciCommand uci
    $hello = Read-UciResponse '^uciok$'
    if (!($hello -match '^option name Substrate .*default substrate ')) { throw 'Substrate disabled' }
    Send-UciCommand ucinewgame
    Send-UciCommand isready
    $first = Read-UciResponse '^readyok$'
    if (!($first -match '^info string laplace database ')) { throw 'Database identity missing' }
    Test-UciSearch 'position startpos' 'go depth 2'
    Test-UciSearch 'position startpos' 'go movetime 250'
    Test-UciSearch 'position startpos moves e2e4' 'go wtime 1000 btime 1000 winc 50 binc 50'
    Test-UciSearch 'position startpos moves e2e4 e7e5' 'go wtime 1000 btime 1000'
    Test-UciSearch 'position startpos' 'go infinite'
    $elapsed.Restart()
    Send-UciCommand "setoption name UCI_Variant value $Variant"
    Send-UciCommand 'position startpos'
    Send-UciCommand isready
    $null = Read-UciResponse '^readyok$'
    Test-UciSearch 'position startpos' 'go depth 1'
    Send-UciCommand quit
    if (!$child.WaitForExit($DeadlineMs) -or $child.ExitCode) { throw 'Unclean Engine shutdown' }
} finally {
    if (!$child.HasExited) {
        $child.StandardInput.Close()
        if (!$child.WaitForExit(2000)) { $child.Kill($true) }
    }
    $child.Dispose()
}
