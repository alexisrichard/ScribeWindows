<#
.SYNOPSIS
End-to-end test of an installed Scribe: a synthetic voice goes through the real pipeline
(VAD, whisper.cpp, render, publish, archive) and the note must appear in the vault.
Run it with Windows PowerShell 5.1, which has System.Speech.
#>
param([Parameter(Mandatory)][string]$Vault)

$ErrorActionPreference = 'Stop'
$scribe = Join-Path $env:LOCALAPPDATA 'Scribe\venv\Scripts\scribe.exe'
$wav = Join-Path $env:RUNNER_TEMP 'synthetic-meeting.wav'

# 48 kHz mono 16-bit, the format the capture app writes.
Add-Type -AssemblyName System.Speech
$voice = New-Object System.Speech.Synthesis.SpeechSynthesizer
$format = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo 48000, ([System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen), ([System.Speech.AudioFormat.AudioChannel]::Mono)
$voice.SetOutputToWaveFile($wav, $format)
# Three DIFFERENT paragraphs, longer than min_duration_s (30 s) together. One paragraph spoken
# three times is a real loop for the pipeline: its repetition check (D-21) fails the job.
$paragraphs = @(
    'Good morning everyone. Today we review the quarterly budget for the project. The first item is the hardware purchase, and the second item is the training plan for the new team.',
    'For the hardware, we compare three offers from our usual suppliers. The cheapest offer arrives in six weeks, which is too late for the launch in the spring.',
    'For the training, two sessions in March are enough. We agree to send the final numbers before Friday. Thank you all, and see you next week.'
)
$builder = New-Object System.Speech.Synthesis.PromptBuilder
foreach ($paragraph in $paragraphs) { $builder.AppendText($paragraph); $builder.AppendBreak([TimeSpan]::FromSeconds(2)) }
$voice.Speak($builder)
$voice.Dispose()

& $scribe process $wav --language en --speakers 1 --run
if ($LASTEXITCODE -ne 0) { throw "scribe process failed with exit code $LASTEXITCODE" }
& $scribe status

$failed = Get-ChildItem (Join-Path $env:USERPROFILE 'Scribe\failed') -ErrorAction SilentlyContinue
if ($failed) { throw "jobs in failed/: $($failed.Name -join ', ')" }

$notes = Get-ChildItem $Vault -Recurse -Filter *.md
if (-not $notes) { throw "no note in $Vault" }
$content = Get-Content $notes[0].FullName -Raw
Write-Host $content
foreach ($word in 'budget', 'training', 'Friday') {
    if ($content -notmatch $word) { throw "the note does not contain '$word'" }
}
$archived = Get-ChildItem (Join-Path $env:USERPROFILE 'Scribe\archive') -Recurse -Filter *.opus
if (-not $archived) { throw 'no archived audio' }
Write-Host "PASS: $($notes[0].Name) and $($archived[0].Name)"
