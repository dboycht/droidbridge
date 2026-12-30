[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$app = Join-Path $PSScriptRoot 'DroidBridge.exe'
if (-not (Test-Path -LiteralPath $app -PathType Leaf)) {
    throw 'Run this script from the extracted DroidBridge Windows package.'
}

$start = [System.Diagnostics.ProcessStartInfo]::new()
$start.FileName = $app
$start.Arguments = '--test-virtual-camera'
$start.UseShellExecute = $false
$start.RedirectStandardOutput = $true
$start.StandardOutputEncoding = [System.Text.Encoding]::UTF8
$start.CreateNoWindow = $true
$process = [System.Diagnostics.Process]::Start($start)
try {
    $output = $process.StandardOutput.ReadToEndAsync()
    if (-not $process.WaitForExit(25000)) {
        if (-not $process.HasExited) {
            try { $process.Kill() }
            catch [System.InvalidOperationException] {
                if (-not $process.HasExited) { throw }
            }
        }
        if ($process.WaitForExit(5000)) {
            $output.GetAwaiter().GetResult()
        }
        Write-Output 'Timeout after 25 seconds. The test did not verify cleanup. Refresh the camera list to confirm the temporary device disappeared.'
        exit 2
    }

    $output.GetAwaiter().GetResult()
    exit $process.ExitCode
}
finally {
    $process.Dispose()
}
