# Copyright (c) Barry Dorrans. All rights reserved.
# Licensed under the MIT License.

[CmdletBinding()]
param(
    [switch] $Apply
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

try {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
}
catch {
    throw 'The paste-enabled app-password dialog requires the Windows Desktop runtime.'
}

$form = [Windows.Forms.Form]::new()
$form.Text = 'MaddyBot label backfill'
$form.FormBorderStyle = [Windows.Forms.FormBorderStyle]::FixedDialog
$form.StartPosition = [Windows.Forms.FormStartPosition]::CenterScreen
$form.ClientSize = [Drawing.Size]::new(420, 145)
$form.MaximizeBox = $false
$form.MinimizeBox = $false

$label = [Windows.Forms.Label]::new()
$label.Text = 'Enter the MaddyBot app password. It will be sent to the local process only.'
$label.AutoSize = $false
$label.Location = [Drawing.Point]::new(12, 12)
$label.Size = [Drawing.Size]::new(396, 38)
$form.Controls.Add($label)

$passwordBox = [Windows.Forms.TextBox]::new()
$passwordBox.UseSystemPasswordChar = $true
$passwordBox.Location = [Drawing.Point]::new(12, 56)
$passwordBox.Size = [Drawing.Size]::new(396, 24)
$form.Controls.Add($passwordBox)

$okButton = [Windows.Forms.Button]::new()
$okButton.Text = 'Continue'
$okButton.DialogResult = [Windows.Forms.DialogResult]::OK
$okButton.Location = [Drawing.Point]::new(232, 98)
$form.Controls.Add($okButton)

$cancelButton = [Windows.Forms.Button]::new()
$cancelButton.Text = 'Cancel'
$cancelButton.DialogResult = [Windows.Forms.DialogResult]::Cancel
$cancelButton.Location = [Drawing.Point]::new(324, 98)
$form.Controls.Add($cancelButton)
$form.AcceptButton = $okButton
$form.CancelButton = $cancelButton

try {
    if ($form.ShowDialog() -ne [Windows.Forms.DialogResult]::OK) {
        Write-Host 'Backfill cancelled; no credentials were sent.'
        return
    }

    $password = $passwordBox.Text
    if ([string]::IsNullOrWhiteSpace($password)) {
        throw 'An app password is required.'
    }

    $repoRoot = Split-Path -Parent $PSScriptRoot
    $projectPath = Join-Path $repoRoot 'src\MaddyBot\MaddyBot.csproj'
    $dotnet = Get-Command dotnet -CommandType Application -ErrorAction Stop
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $dotnet.Source
    $startInfo.WorkingDirectory = $repoRoot
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardInput = $true
    $startInfo.ArgumentList.Add('run')
    $startInfo.ArgumentList.Add('--project')
    $startInfo.ArgumentList.Add($projectPath)
    $startInfo.ArgumentList.Add('--artifacts-path')
    $startInfo.ArgumentList.Add((Join-Path $repoRoot 'artifacts\label-backfill'))
    $startInfo.ArgumentList.Add('--')
    $startInfo.ArgumentList.Add('--backfill-labels')
    if ($Apply) {
        $startInfo.ArgumentList.Add('--apply-label-backfill')
    }

    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    try {
        if (-not $process.Start()) {
            throw 'Unable to start the local MaddyBot backfill process.'
        }

        $process.StandardInput.WriteLine($password)
        $process.StandardInput.Close()
        $passwordBox.Clear()
        $password = $null
        $process.WaitForExit()
        if ($process.ExitCode -ne 0) {
            throw "The local backfill process failed with exit code $($process.ExitCode)."
        }
    }
    finally {
        $process.Dispose()
    }
}
finally {
    $passwordBox.Clear()
    $form.Dispose()
}
